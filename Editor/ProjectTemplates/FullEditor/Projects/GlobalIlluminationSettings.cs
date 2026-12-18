using System.Buffers.Binary;
using System.IO;

namespace BladeEditor.Projects;

internal enum GlobalIlluminationQuality : uint { Low, Medium, High }
internal enum GlobalIlluminationView : uint { Final, WorldDiffuse, RoughReflection, ProbeCoverage, ScreenDetail, HistoryRejection }

internal sealed record GlobalIlluminationSettings
{
    internal const uint CurrentVersion = 1;
    internal const uint ConfigureMessage = 26;
    internal const int PayloadSize = 32;
    internal const float MinimumProbeSpacing = 0.25f;
    internal const float MaximumProbeSpacing = 64;
    internal const float MaximumTraceDistance = 256;

    public uint Version { get; init; } = CurrentVersion;
    public bool Enabled { get; init; }
    public GlobalIlluminationQuality Quality { get; init; } = GlobalIlluminationQuality.Medium;
    public GlobalIlluminationView DebugView { get; init; }
    public float ProbeSpacing { get; init; } = 2;
    public float TraceDistance { get; init; } = 16;
    public bool ContinuousRefresh { get; init; } = true;

    internal static GlobalIlluminationSettings Load(string path)
    {
        GlobalIlluminationSettings settings;
        try
        {
            settings = ProjectFiles.ReadJson<GlobalIlluminationSettings>(path)
                ?? throw new InvalidDataException("Global Illumination settings are empty.");
        }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
        settings.Validate();
        return settings;
    }

    internal void Save(string path)
    {
        Validate();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        ProjectFiles.WriteJson(path, this, overwrite: true);
    }

    internal void Validate()
    {
        if (Version != CurrentVersion || !Enum.IsDefined(Quality) || !Enum.IsDefined(DebugView))
            throw new InvalidDataException("Unsupported Global Illumination settings.");
        if (!float.IsFinite(ProbeSpacing) || ProbeSpacing is < MinimumProbeSpacing or > MaximumProbeSpacing)
            throw new InvalidDataException(FormattableString.Invariant($"Probe spacing must be between {MinimumProbeSpacing} and {MaximumProbeSpacing} m."));
        if (!float.IsFinite(TraceDistance) || TraceDistance < ProbeSpacing || TraceDistance > MaximumTraceDistance)
            throw new InvalidDataException(FormattableString.Invariant($"Trace distance must be at least the probe spacing and no greater than {MaximumTraceDistance} m."));
    }

    internal void Write(Span<byte> payload)
    {
        Validate();
        if (payload.Length != PayloadSize) throw new ArgumentException("Invalid Global Illumination control size.", nameof(payload));
        BinaryPrimitives.WriteUInt32LittleEndian(payload, Version);
        BinaryPrimitives.WriteUInt32LittleEndian(payload[4..], Enabled ? 1u : 0);
        BinaryPrimitives.WriteUInt32LittleEndian(payload[8..], (uint)Quality);
        BinaryPrimitives.WriteUInt32LittleEndian(payload[12..], (uint)DebugView);
        BinaryPrimitives.WriteSingleLittleEndian(payload[16..], ProbeSpacing);
        BinaryPrimitives.WriteSingleLittleEndian(payload[20..], TraceDistance);
        BinaryPrimitives.WriteUInt32LittleEndian(payload[24..], ContinuousRefresh ? 1u : 0);
        BinaryPrimitives.WriteUInt32LittleEndian(payload[28..], 0);
    }
}
