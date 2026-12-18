namespace BladeEditor;

internal enum GameViewSizeMode { FreeAspect, AspectRatio, FixedResolution }

internal readonly record struct GameViewSettings(GameViewSizeMode Mode, int Width, int Height, double Scale, int Display)
{
    internal static GameViewSettings Default => new(GameViewSizeMode.FreeAspect, 1920, 1080, 0, 0);
}

internal readonly record struct GameViewMetrics(int Width, int Height, float Dpi, int DisplayWidth, int DisplayHeight, double Scale);

/// <summary>Logical Game output and its independent physical presentation size.</summary>
internal sealed class GameViewState
{
    internal GameViewSettings Settings { get; private set; } = GameViewSettings.Default;
    internal event Action? Changed;

    internal bool TryApplySettings(GameViewSettings settings, out string? error)
    {
        error = null;
        if (!Enum.IsDefined(settings.Mode)) error = "请选择有效的 Game 尺寸模式。";
        else if (settings.Width is < 1 or > 8192 || settings.Height is < 1 or > 8192)
            error = "宽度与高度必须在 1 到 8192 之间。";
        else if (!double.IsFinite(settings.Scale) || settings.Scale < 0 || settings.Scale > 4 || settings.Scale is > 0 and < .1)
            error = "显示倍率必须为 Fit 或 0.1 到 4 倍。";
        else if (settings.Display is < 0 or > 7) error = "Display 必须在 1 到 8 之间。";
        if (error != null) return false;
        if (Settings == settings) return true;
        Settings = settings;
        Changed?.Invoke();
        return true;
    }

    internal GameViewMetrics Resolve(int availableWidth, int availableHeight, float dpi)
    {
        if (!float.IsFinite(dpi) || dpi <= 0) dpi = 96;
        var settings = Settings;
        if (availableWidth <= 0 || availableHeight <= 0)
            return settings.Mode == GameViewSizeMode.FixedResolution
                ? new(settings.Width, settings.Height, 96, 0, 0, 0) : default;
        int width = availableWidth, height = availableHeight;
        if (settings.Mode == GameViewSizeMode.FixedResolution)
        {
            width = settings.Width;
            height = settings.Height;
            dpi = 96;
        }
        else if (settings.Mode == GameViewSizeMode.AspectRatio)
        {
            double ratio = settings.Width / (double)settings.Height;
            if (availableWidth / (double)availableHeight > ratio) width = Math.Max(1, (int)Math.Floor(availableHeight * ratio));
            else height = Math.Max(1, (int)Math.Floor(availableWidth / ratio));
        }
        double fit = Math.Min(availableWidth / (double)width, availableHeight / (double)height);
        double scale = settings.Mode == GameViewSizeMode.FreeAspect || settings.Scale == 0 ? fit : Math.Min(settings.Scale, fit);
        int displayWidth = Math.Clamp((int)Math.Floor(width * scale + 1e-6), 1, availableWidth);
        int displayHeight = Math.Clamp((int)Math.Floor(height * scale + 1e-6), 1, availableHeight);
        return new(width, height, dpi, displayWidth, displayHeight, scale);
    }
}
