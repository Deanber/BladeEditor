using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using BladeEngine;

namespace BladeEditor;

internal sealed class EditorWindow : IDisposable
{
    private const string Library = NativeRenderHost.Library;
    private readonly nint _window;
    private InteractiveResize? _interactiveResize;
    private ExceptionDispatchInfo? _resizeFailure;
    internal bool IsBorderless { get; }
    internal float UiScale { get; set; } = 1;
    internal float FontPoints { get; private set; } = EditorUI.Theme.Font;
    internal nint Handle => Window(_window);
    internal readonly record struct Bounds(uint Width, uint Height, float Scale);
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Placement(int X, int Y, int Width, int Height);
    internal enum InputKind { PointerMove, PointerDown, PointerUp, PointerLeave, PointerCancel, Wheel, KeyDown, Text, FocusLost, PointerDoubleClick }
    internal enum Key { Tab = 1, Enter = 2, Space = 3, Left, Right, Up, Down, Home, End, Backspace, Delete, Escape = 13, Q, W, E, R, T, Y, F }
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Input(InputKind Kind, int X, int Y, Key Key, uint Character, float Wheel, uint Button);

    internal EditorWindow(bool borderless, uint width = 1360, uint height = 850, string title = "Blade Editor")
    {
        IsBorderless = borderless;
        _window = Create(title, borderless ? 1 : 0, width, height);
        Check(_window != 0);
        SetEditorIcons(Handle);
    }

    internal EditorWindow(EditorWindow owner, string title, Placement placement)
    {
        _window = CreateOwned(title, owner._window, placement.X, placement.Y, placement.Width, placement.Height);
        Check(_window != 0);
        SetEditorIcons(Handle);
    }

    private static void SetEditorIcons(nint window)
    {
        const uint WM_SETICON = 0x80, IMAGE_ICON = 1, LR_SHARED = 0x8000;
        const int SM_CXICON = 11, SM_CXSMICON = 49;
        nint host = GetModuleHandleW(null);
        uint dpi = GetDpiForWindow(window);
        SetIcon(0, SM_CXSMICON);
        SetIcon(1, SM_CXICON);

        void SetIcon(int kind, int metric)
        {
            int size = GetSystemMetricsForDpi(metric, dpi);
            // Windows owns the shared handles for the lifetime of the launcher.
            nint icon = LoadImageW(host, "BLADE_EDITOR_ICON", IMAGE_ICON, size, size, LR_SHARED);
            if (icon != 0) SendMessageW(window, WM_SETICON, kind, icon);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint LoadImageW(nint instance, string name, uint type, int width, int height, uint flags);
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [DllImport("user32.dll")]
    private static extern nint SendMessageW(nint window, uint message, nint wParam, nint lParam);

    internal Placement? WindowPlacement => GetPlacement(_window, out var placement) != 0 ? placement : null;
    internal bool IsOwnedBy(EditorWindow owner) => IsOwnedBy(_window, owner._window) != 0;
    internal bool IsForeground => Foreground(_window) != 0;
    internal bool IsWindowAt(int x, int y) => WindowAt(_window, x, y) != 0;
    internal void Activate() => Activate(_window);
    internal void SetTitle(string title) => Check(SetTitle(_window, title) != 0);
    internal (int X, int Y) ToScreen(int x, int y) { ToScreen(_window, ref x, ref y); return (x, y); }
    internal (int X, int Y) ToClient(int x, int y) { ToClient(_window, ref x, ref y); return (x, y); }

    internal bool Update(out Bounds bounds, out bool redraw)
    {
        int status = Poll(_window, out uint width, out uint height, out float scale, out int paint);
        _resizeFailure?.Throw();
        Check(status >= 0);
        bounds = new(width, height, scale);
        redraw = paint != 0;
        return status != 0;
    }

    internal void SetInteractiveResize(Action<Bounds> redraw)
    {
        _interactiveResize = (width, height, scale) =>
        {
            if (_resizeFailure != null) return;
            try { redraw(new(width, height, scale)); }
            catch (Exception failure) { _resizeFailure = ExceptionDispatchInfo.Capture(failure); }
        };
        SetInteractiveResize(_window, _interactiveResize);
    }

    internal bool Read(out Input input) => NextEvent(_window, out input) != 0;
    internal void InjectPointer(InputKind kind, int x, int y) => Check(InjectPointer(_window, kind, x, y) != 0);
    internal void Wait(uint timeout = 50) => WaitEvents(_window, timeout);
    internal void CancelClose() => CancelClose(_window);
    internal void Resize(uint width, uint height) => Check(ResizeClient(_window, width, height) != 0);
    internal void Begin(uint color = EditorUI.Theme.Surface)
    {
        FontPoints = EditorFontSize.Points;
        BeginPaint(_window, color);
    }
    internal void BeginOverlay() => BeginOverlay(_window);
    internal bool SetOverlay(bool enabled) => SetOverlay(_window, enabled ? 1 : 0) != 0;
    internal void SetClip(float x, float y, float width, float height) =>
        SetClip(_window, 1, x * UiScale, y * UiScale, width * UiScale, height * UiScale);
    internal void ClearClip() => SetClip(_window, 0, 0, 0, 0, 0);
    // Keep the point difference between headings and labels as the base size changes.
    private float ScaledPoints(float points) => (FontPoints + (points - EditorUI.Theme.Font)) * UiScale;

    internal float MeasureTextWidth(string text, float points, int weight = 400, bool monospace = false)
    {
        if (text.Length == 0) return 0;
        Check(MeasureText(_window, text, ScaledPoints(points), weight, monospace ? 1 : 0, out float width) != 0);
        return width / UiScale + (monospace ? 0 : 2);
    }

    internal void Paint(float x, float y, float width, float height, uint color, string? text = null, float points = EditorUI.Theme.Body) =>
        Check(Draw(_window, x * UiScale, y * UiScale, width * UiScale, height * UiScale, color, text, ScaledPoints(points)) != 0);
    internal void PaintText(float x, float y, float width, float height, uint color, string text, float points, int weight) =>
        Check(DrawText(_window, x * UiScale, y * UiScale, width * UiScale, height * UiScale, color, text, ScaledPoints(points), weight) != 0);
    internal void PaintRounded(float x, float y, float width, float height, float radius, uint color) =>
        Check(DrawRounded(_window, x * UiScale, y * UiScale, width * UiScale, height * UiScale, radius * UiScale, color) != 0);
    internal void PaintCode(float x, float y, float width, float height, uint color, string text, float points) =>
        Check(DrawCode(_window, x * UiScale, y * UiScale, width * UiScale, height * UiScale, color, text, ScaledPoints(points)) != 0);
    internal void PaintArrow(float x, float y, float width, float height, uint color, int shape) =>
        Check(DrawArrow(_window, x * UiScale, y * UiScale, width * UiScale, height * UiScale, color, shape) != 0);
    internal unsafe void PaintImage(ulong id, float x, float y, float width, float height, Projects.VirtualTextureImageSource image)
    {
        fixed (byte* pixels = image.Rgba)
            Check(DrawImage(_window, id, x * UiScale, y * UiScale, width * UiScale, height * UiScale, (uint)image.Width, (uint)image.Height,
                pixels, (uint)image.Rgba.Length) != 0);
    }
    internal void Commit(nint service, ulong binding, int x, int y, int width, int height, int renderWidth, int renderHeight, bool game) =>
        Check(EndPaint(_window, service, binding, x, y, width, height, renderWidth, renderHeight, game ? 1 : 0) != 0);
    public void Dispose()
    {
        if (_interactiveResize != null) SetInteractiveResize(_window, null);
        Destroy(_window);
    }

    private static void Check(bool ok)
    {
        if (!ok) throw new IOException(Marshal.PtrToStringUTF8(Error()) ?? "Editor window operation failed.");
    }


    [DllImport(Library, EntryPoint = "BladeEditorApp_Create", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint Create([MarshalAs(UnmanagedType.LPUTF8Str)] string title, int borderless, uint width, uint height);
    [DllImport(Library, EntryPoint = "BladeEditorApp_CreateOwned", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint CreateOwned([MarshalAs(UnmanagedType.LPUTF8Str)] string title, nint owner, int x, int y, int width, int height);
    [DllImport(Library, EntryPoint = "BladeEditorApp_GetPlacement", CallingConvention = CallingConvention.Cdecl)]
    private static extern int GetPlacement(nint app, out Placement placement);
    [DllImport(Library, EntryPoint = "BladeEditorApp_ToScreen", CallingConvention = CallingConvention.Cdecl)]
    private static extern void ToScreen(nint app, ref int x, ref int y);
    [DllImport(Library, EntryPoint = "BladeEditorApp_ToClient", CallingConvention = CallingConvention.Cdecl)]
    private static extern void ToClient(nint app, ref int x, ref int y);
    [DllImport(Library, EntryPoint = "BladeEditorApp_IsOwnedBy", CallingConvention = CallingConvention.Cdecl)]
    private static extern int IsOwnedBy(nint app, nint owner);
    [DllImport(Library, EntryPoint = "BladeEditorApp_IsForeground", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Foreground(nint app);
    [DllImport(Library, EntryPoint = "BladeEditorApp_IsWindowAt", CallingConvention = CallingConvention.Cdecl)]
    private static extern int WindowAt(nint app, int x, int y);
    [DllImport(Library, EntryPoint = "BladeEditorApp_Activate", CallingConvention = CallingConvention.Cdecl)]
    private static extern void Activate(nint app);
    [DllImport(Library, EntryPoint = "BladeEditorApp_SetTitle", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SetTitle(nint app, [MarshalAs(UnmanagedType.LPUTF8Str)] string title);
    [DllImport(Library, EntryPoint = "BladeEditorApp_Destroy", CallingConvention = CallingConvention.Cdecl)]
    private static extern void Destroy(nint app);
    [DllImport(Library, EntryPoint = "BladeEditorApp_Error", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint Error();
    [DllImport(Library, EntryPoint = "BladeEditorApp_Poll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Poll(nint app, out uint width, out uint height, out float scale, out int redraw);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void InteractiveResize(uint width, uint height, float dpiScale);
    [DllImport(Library, EntryPoint = "BladeEditorApp_SetInteractiveResize", CallingConvention = CallingConvention.Cdecl)]
    private static extern void SetInteractiveResize(nint app, InteractiveResize? callback);
    [DllImport(Library, EntryPoint = "BladeEditorApp_NextEvent", CallingConvention = CallingConvention.Cdecl)]
    private static extern int NextEvent(nint app, out Input input);
    [DllImport(Library, EntryPoint = "BladeEditorApp_InjectPointer", CallingConvention = CallingConvention.Cdecl)]
    private static extern int InjectPointer(nint app, InputKind kind, int x, int y);
    [DllImport(Library, EntryPoint = "BladeEditorApp_Wait", CallingConvention = CallingConvention.Cdecl)]
    private static extern void WaitEvents(nint app, uint milliseconds);
    [DllImport(Library, EntryPoint = "BladeEditorApp_CancelClose", CallingConvention = CallingConvention.Cdecl)]
    private static extern void CancelClose(nint app);
    [DllImport(Library, EntryPoint = "BladeEditorApp_ResizeClient", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ResizeClient(nint app, uint width, uint height);
    [DllImport(Library, EntryPoint = "BladeEditorApp_Window", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint Window(nint app);
    [DllImport(Library, EntryPoint = "BladeEditorApp_BeginPaint", CallingConvention = CallingConvention.Cdecl)]
    private static extern void BeginPaint(nint app, uint color);
    [DllImport(Library, EntryPoint = "BladeEditorApp_BeginOverlay", CallingConvention = CallingConvention.Cdecl)]
    private static extern void BeginOverlay(nint app);
    [DllImport(Library, EntryPoint = "BladeEditorApp_SetOverlay", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SetOverlay(nint app, int enabled);
    [DllImport(Library, EntryPoint = "BladeEditorApp_SetClip", CallingConvention = CallingConvention.Cdecl)]
    private static extern void SetClip(nint app, int enabled, float x, float y, float width, float height);
    [DllImport(Library, EntryPoint = "BladeEditorApp_MeasureText", CallingConvention = CallingConvention.Cdecl)]
    private static extern int MeasureText(nint app, [MarshalAs(UnmanagedType.LPUTF8Str)] string text,
        float points, int weight, int monospace, out float width);
    [DllImport(Library, EntryPoint = "BladeEditorApp_Paint", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Draw(nint app, float x, float y, float w, float h, uint color,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? text, float font);
    [DllImport(Library, EntryPoint = "BladeEditorApp_PaintText", CallingConvention = CallingConvention.Cdecl)]
    private static extern int DrawText(nint app, float x, float y, float w, float h, uint color,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string text, float font, int weight);
    [DllImport(Library, EntryPoint = "BladeEditorApp_PaintCode", CallingConvention = CallingConvention.Cdecl)]
    private static extern int DrawCode(nint app, float x, float y, float w, float h, uint color,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string text, float font);
    [DllImport(Library, EntryPoint = "BladeEditorApp_PaintRounded", CallingConvention = CallingConvention.Cdecl)]
    private static extern int DrawRounded(nint app, float x, float y, float w, float h, float radius, uint color);
    [DllImport(Library, EntryPoint = "BladeEditorApp_PaintArrow", CallingConvention = CallingConvention.Cdecl)]
    private static extern int DrawArrow(nint app, float x, float y, float w, float h, uint color, int shape);
    [DllImport(Library, EntryPoint = "BladeEditorApp_PaintImage", CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe int DrawImage(nint app, ulong id, float x, float y, float w, float h,
        uint width, uint height, byte* pixels, uint bytes);
    [DllImport(Library, EntryPoint = "BladeEditorApp_EndPaint", CallingConvention = CallingConvention.Cdecl)]
    private static extern int EndPaint(nint app, nint service, ulong binding, int x, int y, int width, int height,
        int renderWidth, int renderHeight, int game);
}
