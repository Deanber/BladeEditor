using BladeEditor.Extensibility;
using BladeEditor.Projects;
using BladeEngine.Rendering;

namespace BladeEditor;

internal sealed partial class Program
{
    private const string GraphicsSettingsPath = "Project/Graphics";
    private const string FsrSettingsPath = GraphicsSettingsPath + "/AMD FSR";

    private void DrawGraphicsSettings(IInspectorFields fields)
    {
        if (_pipeline is not { } pipeline)
        {
            fields.Message("The render pipeline is unavailable.");
            return;
        }

        var settings = pipeline.Settings;
        fields.Header("Viewport rendering");
        fields.Toggle("High Quality Scene", () => settings.HighQualityScene, value => UpdatePipeline(settings with { HighQualityScene = value }));
        fields.Toggle("High Quality Game", () => settings.HighQualityGame, value => UpdatePipeline(settings with { HighQualityGame = value }));
        if (settings.HighQualityScene || settings.HighQualityGame)
            fields.Choice("Diagnostic", Enum.GetValues<RenderPipelineDiagnostic>(), () => settings.Diagnostic,
                value => UpdatePipeline(settings with { Diagnostic = value }));
        else
            fields.ReadOnlyText("Diagnostic", "Requires high quality");
        fields.FloatNumber("Render Scale", () => settings.RenderScale, value => UpdatePipeline(settings with { RenderScale = (float)value }), "Render scale (0.25–2)");
        fields.Choice("MSAA", new uint[] { 1, 2, 4, 8 }, () => settings.MsaaSamples, value => UpdatePipeline(settings with { MsaaSamples = value }));
        fields.Toggle("HDR", () => settings.AllowHdr, value => UpdatePipeline(settings with { AllowHdr = value }));
        fields.Toggle("Post Processing", () => settings.AllowPostProcessing, value => UpdatePipeline(settings with { AllowPostProcessing = value }));
        fields.Message("High quality requires HDR and uses single-sample targets.");
        const string prefix = GraphicsSettingsPath + "/";
        foreach (var page in _editorSettings.Providers)
            if (page.scope == SettingsScope.Project && page.settingsPath.StartsWith(prefix, StringComparison.Ordinal) &&
                !page.settingsPath.AsSpan(prefix.Length).Contains('/'))
                fields.Button(page.label, page.label, () => _editorSettings.OpenProjectSettings(page.settingsPath));

        fields.Header("High-quality color grading");
        fields.FloatNumber("Saturation", () => settings.ColorSaturation, value => UpdatePipeline(settings with { ColorSaturation = (float)value }));
        fields.FloatNumber("Red Filter", () => settings.ColorFilterRed, value => UpdatePipeline(settings with { ColorFilterRed = (float)value }));
        fields.FloatNumber("Green Filter", () => settings.ColorFilterGreen, value => UpdatePipeline(settings with { ColorFilterGreen = (float)value }));
        fields.FloatNumber("Blue Filter", () => settings.ColorFilterBlue, value => UpdatePipeline(settings with { ColorFilterBlue = (float)value }));

        fields.Header("Renderer features");
        int builtInBloom = pipeline.Features.FindIndex(feature => feature is BloomFeature
            { Name: "Bloom", InjectionPoint: RenderPassEvent.BeforePostProcessing });
        fields.Toggle("Bloom", () => builtInBloom >= 0, enabled =>
        {
            var features = pipeline.Features.ToList();
            if (enabled) features.Add(new BloomFeature());
            else features.RemoveAt(builtInBloom);
            UpdatePipeline(settings, features);
        });
        if (builtInBloom >= 0) DrawBloom(builtInBloom, (BloomFeature)pipeline.Features[builtInBloom]);
        for (int index = 0; index < pipeline.Features.Count; ++index)
        {
            if (index == builtInBloom) continue;
            int pass = index;
            var feature = pipeline.Features[pass];
            string name = feature switch
            {
                BloomFeature bloomPass => bloomPass.Name,
                FullscreenRendererFeature shader => shader.Name,
                _ => feature.GetType().Name
            };
            fields.Header(name);
            if (feature is BloomFeature bloom) DrawBloom(pass, bloom);
            fields.Button("Remove Pass", $"Remove {name}", () =>
                UpdatePipeline(settings, pipeline.Features.Where((_, slot) => slot != pass)));
        }

        void DrawBloom(int pass, BloomFeature bloom)
        {
            fields.FloatNumber("Bloom Threshold", () => bloom.Threshold, value => ChangeBloom(replacement => replacement.Threshold = (float)value));
            fields.FloatNumber("Bloom Intensity", () => bloom.Intensity, value => ChangeBloom(replacement => replacement.Intensity = (float)value));
            fields.FloatNumber("Bloom Radius", () => bloom.Radius, value => ChangeBloom(replacement => replacement.Radius = (float)value));

            bool ChangeBloom(Action<BloomFeature> edit)
            {
                // Keep the original pass intact so a failed save can restore the previous pipeline.
                var replacement = new BloomFeature { Name = bloom.Name, InjectionPoint = bloom.InjectionPoint,
                    Threshold = bloom.Threshold, Intensity = bloom.Intensity, Radius = bloom.Radius };
                edit(replacement);
                if (replacement.Threshold < 0 || replacement.Intensity < 0 || replacement.Radius is < 1 or > 8)
                    throw new ArgumentException("Bloom threshold and intensity must be non-negative. Radius must be between 1 and 8.");
                var features = pipeline.Features.ToArray();
                features[pass] = replacement;
                return UpdatePipeline(settings, features);
            }
        }
    }

    private readonly record struct FsrChoice(RenderPipelineFsrMode Mode)
    {
        public override string ToString() => Mode switch
        {
            RenderPipelineFsrMode.Off => "Disabled",
            RenderPipelineFsrMode.NativeAA => "Native AA",
            RenderPipelineFsrMode.UltraPerformance => "Ultra Performance",
            _ => Mode.ToString()
        };
    }

    private static readonly FsrChoice[] FsrChoices = Enum.GetValues<RenderPipelineFsrMode>().Select(mode => new FsrChoice(mode)).ToArray();
    private readonly Dictionary<ViewportKind, (ulong Binding, FsrStatusEvent Report)> _fsrByView = [];

    private void ObserveFsrStatus(ReadOnlySpan<byte> payload)
    {
        // Scene and Game can share a single dock surface or render in separate windows.
        foreach (var surface in Surfaces())
        {
            if (surface.ViewportWidth <= 0 || !FsrStatusEvent.TryRead(payload, surface.Viewport, out var report)) continue;
            var view = surface.Game ? ViewportKind.Game : ViewportKind.Scene;
            if (_fsrByView.TryGetValue(view, out var previous) && previous == (surface.Viewport, report)) return;
            _fsrByView[view] = (surface.Viewport, report);
            if (IsSettingsPageVisible(FsrSettingsPath)) _dirty = true;
            break;
        }
    }

    private void DrawFsrSettings(IInspectorFields fields)
    {
        if (_pipeline is not { } pipeline)
        {
            fields.Message("The render pipeline is unavailable.");
            return;
        }

        var settings = pipeline.Settings;
        if (CanEditProjectSettings)
            fields.Choice("FSR mode", FsrChoices, () => new FsrChoice(settings.FsrMode), choice =>
            {
                if (choice.Mode != settings.FsrMode) UpdatePipeline(settings with { FsrMode = choice.Mode });
            });
        else fields.ReadOnlyText("FSR mode", new FsrChoice(settings.FsrMode).ToString());
        fields.Message("FSR applies to high-quality rendering. Native AA uses the output resolution. Upscaling modes use a lower render resolution.");
        if (!_renderer.IsConnected)
        {
            fields.Message("Renderer disconnected.");
            return;
        }

        var scene = ReadReport(ViewportKind.Scene, "scene");
        var game = ReadReport(ViewportKind.Game, "game");
        if ((scene?.SupportedModes ?? game?.SupportedModes) is uint mask)
        {
            var supported = FsrChoices.Where(choice => choice.Mode != RenderPipelineFsrMode.Off && (mask & (1u << (int)choice.Mode)) != 0).ToArray();
            fields.Message(supported.Length == 0 ? "FSR is unavailable on this device." : $"Supported modes · {string.Join(", ", supported)}");
        }
        else fields.Message("FSR capabilities have not been reported.");
        ShowStatus("Scene", scene?.Viewport);
        ShowStatus("Game", game?.Viewport);

        FsrStatusEvent? ReadReport(ViewportKind view, string tab) =>
            _fsrByView.TryGetValue(view, out var sample) && FindDockPanel(tab) is { } panel &&
            SurfaceFor(panel.Tree)?.Viewport == sample.Binding ? sample.Report : null;

        void ShowStatus(string title, FsrViewportStatus? viewport)
        {
            fields.Header(title);
            if (viewport is not { } status || status.RequestedQuality != settings.FsrMode)
            {
                fields.Message("Waiting for a status report from this view.");
                return;
            }
            fields.ReadOnlyText("Backend", status.Backend);
            fields.ReadOnlyText("Active Resolve", status.ResolvePath);
            if (!string.IsNullOrWhiteSpace(status.ProviderVersion)) fields.ReadOnlyText("Provider", status.ProviderVersion);
            if (status.RenderSize is (> 0, > 0) && status.OutputSize is (> 0, > 0))
            {
                fields.ReadOnlyText("Render Size", $"{status.RenderSize.Width} × {status.RenderSize.Height}");
                fields.ReadOnlyText("Output Size", $"{status.OutputSize.Width} × {status.OutputSize.Height}");
            }
            if (!string.IsNullOrWhiteSpace(status.Detail)) fields.Message(status.Detail);
        }
    }
}
