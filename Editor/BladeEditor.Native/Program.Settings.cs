using System.Globalization;
using BladeEditor.Extensibility;
using BladeEditor.Projects;
using BladeEngine.Rendering;

namespace BladeEditor;

internal sealed partial class Program
{
    private readonly EditorSettingsRegistry _editorSettings = new();
    private bool CanEditProjectSettings => _document.Workspace.Project != null && !_document.Workspace.IsPlaying &&
        !_document.Workspace.IsCompilingScripts && _compileTask is not { IsCompleted: false };
    private string PipelinePath => ProjectSettingsPath("RenderPipeline.json");
    private string ProjectSettingsPath(string name) =>
        Path.Combine(_document.Workspace.Project!.RootDirectory, "ProjectSettings", name);

    private void InitializeSettings()
    {
        _editorSettings.OpenRequested += ShowSettings;
        _editorSettings.RepaintRequested += () => _dirty = true;
        _editorSettings.Changed += (_, _) =>
        {
            ReleaseClosedSettingsPages();
            _dirty = true;
        };

        Register("Project/Player", DrawPlayerSettings, ["runtime", "scripting backend", "aot", "jit", "precision", "frame rate", "fps", "initial window", "resolution", "borderless", "初始窗口", "分辨率", "无边框",
            "project name", "product name", "company name", "version", "icon", "ico", "startup logo", "splash", "项目名称", "公司名称", "版本号", "图标", "缩略图", "启动画面", "启动logo",
            "package protection", "encryption", "key", "obfuscation", "打包", "加密", "密钥", "混淆"]);
        Register("Project/Tags and Layers", DrawTagAndLayerSettings, ["layers", "culling", "mask"]);
        Register(GraphicsSettingsPath, DrawGraphicsSettings,
            ["rendering", "pipeline", "high quality", "diagnostic", "hdr", "msaa", "bloom", "render scale"]);
        Register("Project/Graphics APIs", DrawGraphicsApiSettings, ["backend", "dx11", "dx12", "vulkan", "priority"]);
        Register(FsrSettingsPath, DrawFsrSettings, ["rendering", "temporal", "upscaling", "native aa"], DrawFsrSettings);
        Register(GraphicsSettingsPath + "/Global Illumination", DrawGlobalIlluminationSettings,
            ["gi", "probes", "cache", "bounce", "indirect", "reflection", "history"], DrawGiDiagnostics);
        Register("Preferences/General", DrawGeneralPreferences, ["assets", "auto refresh", "import"], scope: SettingsScope.User);
        Register("Preferences/Appearance", DrawAppearancePreferences, ["scale", "zoom", "interface", "display", "font", "text", "字号", "字体"], scope: SettingsScope.User);
        Register("Preferences/External Tools", DrawExternalToolsPreferences,
            ["script", "shader", "visual studio", "code", "editor"], scope: SettingsScope.User);

        void Register(string path, Action<IInspectorFields> draw, string[] keywords,
            Action<IInspectorFields>? readOnly = null, SettingsScope scope = SettingsScope.Project) =>
            _editorSettings.Register(new SettingsProvider(path, scope, keywords)
            {
                drawHandler = draw, drawReadOnlyHandler = readOnly
            });
    }

    private void DrawGeneralPreferences(IInspectorFields fields)
    {
        fields.Toggle("Auto Refresh", () => EditorPrefs.GetBool(EditorUserPreferences.AutoRefresh, true), enabled =>
        {
            EditorPrefs.SetBool(EditorUserPreferences.AutoRefresh, enabled);
            WatchAssets();
        });
        fields.Message("Automatically refresh project assets when files change.");
    }

    private static void DrawAppearancePreferences(IInspectorFields fields)
    {
        fields.Choice("UI Scale (%)", DockLayoutState.ScalePresets, ReadUiScale,
            value => EditorPrefs.SetInt(EditorUserPreferences.UiScalePercent, value));
        fields.Text("Font Size (pt)", () => EditorFontSize.Points.ToString("F1", CultureInfo.InvariantCulture),
            EditorFontSize.TrySave, "Enter a font size from 7.5 to 12.0 pt.");
        fields.Message($"7.5–12.0 pt in 0.1 pt steps. Default {EditorUI.Theme.Font:F1} pt.");
    }

    private void DrawExternalToolsPreferences(IInspectorFields fields)
    {
        const string key = EditorUserPreferences.ExternalScriptEditor;
        fields.Text("External Editor", () => EditorPrefs.GetString(key), Save, "Select an existing editor application.");
        fields.Button("Browse", "Browse…", () =>
        {
            if (WindowsDialogs.Pick(_window.Handle, "Applications\0*.exe\0All files\0*.*\0\0") is { } file) Save(file);
        });
        fields.Button("Automatic", "Automatic", () => Save(""));
        fields.Message("C# scripts and shaders use the same external editor.");

        static bool Save(string value)
        {
            value = value.Trim();
            if (value.Length != 0 && (!Path.IsPathFullyQualified(value) || !File.Exists(value))) return false;
            EditorPrefs.SetString(key, value);
            return true;
        }
    }

    private bool UpdatePipeline(RenderPipelineSettings settings, IEnumerable<ScriptableRendererFeature>? features = null)
    {
        if (!CanEditProjectSettings || _pipeline is not { } previous)
            throw new InvalidOperationException("Project graphics settings are unavailable during Play or script compilation.");
        var candidate = new RenderPipelineAsset { Settings = settings };
        candidate.Features.AddRange(features ?? previous.Features);
        if (!candidate.Apply(_renderer)) throw new IOException(_renderer.LastError);
        try { candidate.Save(PipelinePath); }
        catch
        {
            if (!previous.Apply(_renderer)) SetActivePipeline(candidate);
            throw;
        }
        SetActivePipeline(candidate);
        return true;
    }

    private void SetActivePipeline(RenderPipelineAsset pipeline)
    {
        _pipeline = pipeline;
        _publisher.SetTemporalIdentities(pipeline.Settings.HighQualityScene || pipeline.Settings.HighQualityGame);
        _publisher.InvalidateContent();
        _publish = _dirty = true;
    }

    private static int ReadUiScale()
    {
        int percent = EditorPrefs.GetInt(EditorUserPreferences.UiScalePercent, 100);
        return DockLayoutState.ScalePresets.Contains(percent) ? percent : 100;
    }
}

internal static class EditorFontSize
{
    internal static float Points
    {
        get
        {
            int tenths = EditorPrefs.GetInt(EditorUserPreferences.FontSizeTenths);
            return tenths is >= 75 and <= 120 ? tenths / 10f : EditorUI.Theme.Font;
        }
    }

    internal static bool TrySave(string value)
    {
        const NumberStyles style = NumberStyles.AllowDecimalPoint;
        value = value.Trim();
        if (!decimal.TryParse(value, style, CultureInfo.InvariantCulture, out decimal points) &&
            !decimal.TryParse(value, style, CultureInfo.CurrentCulture, out points)) return false;
        if (points is < 7.5m or > 12m) return false;
        EditorPrefs.SetInt(EditorUserPreferences.FontSizeTenths, (int)decimal.Round(points * 10, 0, MidpointRounding.AwayFromZero));
        return true;
    }
}
