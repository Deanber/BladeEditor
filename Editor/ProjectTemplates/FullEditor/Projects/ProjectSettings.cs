using System.IO;
using BladeEngine;

namespace BladeEditor.Projects;

internal sealed record InitialWindowSettings
{
    internal const int MaxDimension = 16384;
    public int Width { get; init; } = 1280;
    public int Height { get; init; } = 720;
    public bool Borderless { get; init; }

    internal static bool ValidDimension(double pixels) =>
        pixels is >= 1 and <= MaxDimension && pixels == Math.Truncate(pixels);
}

internal enum PlayerScriptingBackend { JIT, AOT }

internal sealed record ProjectSettings
{
    internal const int LayerCount = 32;
    internal static IReadOnlyList<string> DefaultLayerNames { get; } =
        Enumerable.Range(0, LayerCount).Select(index => index == 0 ? "Default" : "Layer " + index).ToArray();
    internal static IReadOnlyList<string> DefaultTagNames { get; } = Array.AsReadOnly(new[]
    {
        "Untagged", "Respawn", "Finish", "EditorOnly", "MainCamera", "Player", "GameController"
    });
    public IReadOnlyList<string> TagNames { get; init; } = DefaultTagNames;
    public IReadOnlyList<string> LayerNames { get; init; } = DefaultLayerNames;
    public TransformPrecision NewScenePrecision { get; init; } = TransformPrecision.Double;
    public string PlayRuntimeId { get; init; } = RuntimeModuleIds.Game;
    public int TargetFrameRate { get; init; } = RuntimeLaunchRequest.DefaultTargetFrameRate;

    public string ProductName { get; init; } = "";
    public string CompanyName { get; init; } = "";
    public string Version { get; init; } = "1.0.0";
    public bool UsePlayerIcon { get; init; }
    public bool ShowStartupLogo { get; init; }
    public double StartupLogoSeconds { get; init; } = 2;

    internal string DisplayName(string projectName) => ProductName.Length == 0 ? projectName : ProductName;
    internal static bool ValidName(string? text) => text is { Length: <= 128 } && !text.Any(char.IsControl);
    internal static bool ValidVersion(string? text) => text is { Length: <= 23 } &&
        text.Split('.') is { Length: >= 2 and <= 4 } parts &&
        parts.All(p => p.Length is >= 1 and <= 5 && p.All(char.IsAsciiDigit) && ushort.TryParse(p, out _));
    internal static bool ValidLogoSeconds(double seconds) => seconds is >= 0.5 and <= 10;

    public InitialWindowSettings InitialWindow { get; init; } = new();
    [System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<PlayerScriptingBackend>))]
    public PlayerScriptingBackend ScriptingBackend { get; init; } = PlayerScriptingBackend.JIT;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PlayerKeyId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool StreamPlayerAssets { get; init; }

    internal ProjectSettings Validate()
    {
        if (!ValidName(ProductName) || !ValidName(CompanyName))
            throw new InvalidDataException("Player names must be a single line of up to 128 characters.");
        if (!ValidVersion(Version))
            throw new InvalidDataException("Use a Player version like 1.0.0 with 2 to 4 numbers from 0 to 65535.");
        if (!ValidLogoSeconds(StartupLogoSeconds))
            throw new InvalidDataException("Startup logo duration must be between 0.5 and 10 seconds.");
        if (!Enum.IsDefined(ScriptingBackend)) throw new InvalidDataException("Unknown Player scripting backend.");
        if (PlayerKeyId is { } id && (id.Length != 64 || !id.All(char.IsAsciiHexDigitUpper) || id.All(c => c == '0')))
            throw new InvalidDataException("Invalid Player build key fingerprint.");
        if (LayerNames.Count != LayerCount || LayerNames.Any(name => string.IsNullOrWhiteSpace(name)))
            throw new InvalidDataException("Project settings require 32 named layers.");
        if (TagNames == null || TagNames.Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException("Tag names cannot be empty.");
        var tags = TagNames.Select(name => name.Trim()).ToArray();
        if (tags.Distinct(StringComparer.Ordinal).Count() != tags.Length)
            throw new InvalidDataException("Tag names must be unique. Names are case-sensitive.");
        if (DefaultTagNames.Any(name => !tags.Contains(name, StringComparer.Ordinal)))
            throw new InvalidDataException("Built-in tags cannot be removed.");
        if (!Enum.IsDefined(NewScenePrecision) || TargetFrameRate is < RuntimeLaunchRequest.MinTargetFrameRate or > RuntimeLaunchRequest.MaxTargetFrameRate)
            throw new InvalidDataException("Invalid transform precision or target frame rate.");
        if (InitialWindow == null || !InitialWindowSettings.ValidDimension(InitialWindow.Width) ||
            !InitialWindowSettings.ValidDimension(InitialWindow.Height))
            throw new InvalidDataException($"Player window dimensions must be between 1 and {InitialWindowSettings.MaxDimension} pixels.");
        return this with { ProductName = ProductName.Trim(), CompanyName = CompanyName.Trim(),
            LayerNames = LayerNames.ToArray(), TagNames = tags };
    }
}
