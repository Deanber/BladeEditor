using BladeEditor.Extensibility;
using System.Diagnostics;
using BladeEditor.Projects;

namespace BladeEditor;

internal sealed partial class Program
{
    private GlobalIlluminationSettings _gi = new(), _giDraft = new(), _appliedGi = new();
    private string? _giStatus;
    private string GiPath => ProjectSettingsPath("GlobalIllumination.json");
    private ViewportKind _giViewport;
    private readonly Dictionary<ViewportKind, (GlobalIlluminationDiagnostics Data, long Received)> _giPaths = new();
    private long _giRefresh;

    private void LoadGiSettings()
    {
        _giViewport = ViewportKind.Scene;
        _giStatus = null;
        try { _gi = GlobalIlluminationSettings.Load(GiPath); }
        catch (Exception error) when (ProjectFiles.IsOperationError(error))
        {
            _gi = new();
            _giStatus = "Could not load GI settings. Using defaults. " + error.Message;
        }
        _giDraft = _gi;
        try { ApplyGi(_gi); }
        catch (IOException error)
        {
            _giStatus = _giStatus == null ? error.Message : _giStatus + " " + error.Message;
        }
        if (_giStatus != null) Log(_giStatus);
    }

    private void DrawGlobalIlluminationSettings(IInspectorFields fields)
    {
        if (_giStatus != null) fields.Message(_giStatus);
        if (CanEditProjectSettings && _renderer.IsConnected)
        {
            var project = _document.Workspace.Project;
            // Spacing and trace distance must validate together when the draft is saved.
            fields.Toggle("Enabled", () => _giDraft.Enabled, value => _giDraft = _giDraft with { Enabled = value });
            fields.Choice("Quality", Enum.GetValues<GlobalIlluminationQuality>(), () => _giDraft.Quality,
                value => _giDraft = _giDraft with { Quality = value });
            fields.FloatNumber("Probe Spacing (m)", () => _giDraft.ProbeSpacing, value =>
            {
                if (!float.IsFinite((float)value)) return false;
                _giDraft = _giDraft with { ProbeSpacing = (float)value };
                return true;
            });
            fields.FloatNumber("Trace Distance (m)", () => _giDraft.TraceDistance, value =>
            {
                if (!float.IsFinite((float)value)) return false;
                _giDraft = _giDraft with { TraceDistance = (float)value };
                return true;
            });
            fields.Toggle("Continuous Refresh", () => _giDraft.ContinuousRefresh, value => _giDraft = _giDraft with { ContinuousRefresh = value });
            fields.Choice("Debug View", Enum.GetValues<GlobalIlluminationView>(), () => _giDraft.DebugView,
                value => _giDraft = _giDraft with { DebugView = value });
            fields.Button("Save Global Illumination settings", "Save", () =>
            {
                if (project != _document.Workspace.Project) return;
                try { SaveGi(_giDraft); }
                catch (Exception error) when (ProjectFiles.IsOperationError(error))
                {
                    _giStatus = error.Message;
                    Log(error.Message);
                }
            });
            if (_giDraft != _gi)
                fields.Button("Revert GI changes", "Revert Changes", () => _giDraft = _gi);
        }
        DrawGiDiagnostics(fields);
    }

    private void ApplyGi(GlobalIlluminationSettings settings)
    {
        Span<byte> payload = stackalloc byte[GlobalIlluminationSettings.PayloadSize];
        settings.Write(payload);
        if (!_native.Submit(GlobalIlluminationSettings.ConfigureMessage, payload))
            throw new IOException("The renderer rejected the GI configuration. " + _native.LastError);
        _appliedGi = settings;
        _giPaths.Clear();
        _publisher.InvalidateContent();
        _publish = _dirty = true;
    }

    private void SaveGi(GlobalIlluminationSettings settings)
    {
        if (!CanEditProjectSettings || !_renderer.IsConnected)
            throw new InvalidOperationException("Stop Play and connect the renderer before changing GI settings.");
        var previous = _appliedGi;
        ApplyGi(settings);
        try { settings.Save(GiPath); }
        catch (Exception saveError) when (ProjectFiles.IsOperationError(saveError))
        {
            try { ApplyGi(previous); }
            catch (IOException restoreError)
            {
                throw new IOException("GI changed for this session only. Saving and restoring the previous settings failed.",
                    new AggregateException(saveError, restoreError));
            }
            throw new IOException("Could not save GI. Restored the previous renderer settings. " + saveError.Message, saveError);
        }
        _gi = _giDraft = settings;
        _giStatus = null;
        _status = "Global Illumination settings saved.";
    }

    private void ObserveGlobalIllumination(GlobalIlluminationDiagnostics diagnostics) =>
        _giPaths[diagnostics.Viewport] = (diagnostics, Stopwatch.GetTimestamp());

    private void TickGlobalIllumination()
    {
        if (!_giPaths.TryGetValue(_giViewport, out var sample) || Stopwatch.GetElapsedTime(_giRefresh).TotalMilliseconds < 250) return;
        long previous = _giRefresh;
        _giRefresh = Stopwatch.GetTimestamp();
        bool becameStale = Stopwatch.GetElapsedTime(sample.Received, previous).TotalSeconds <= 2 &&
            Stopwatch.GetElapsedTime(sample.Received, _giRefresh).TotalSeconds > 2;
        if ((sample.Received > previous || becameStale) && IsSettingsPageVisible("Project/Graphics/Global Illumination"))
            _dirty = true;
    }

    private void DrawGiDiagnostics(IInspectorFields fields)
    {
        fields.Header("Viewport Diagnostics");
        if (!_renderer.IsConnected)
        {
            _giPaths.Clear();
            fields.Message("Renderer disconnected.");
            return;
        }
        fields.Choice("Viewport", Enum.GetValues<ViewportKind>(), () => _giViewport, value => _giViewport = value);
        if (!_giPaths.TryGetValue(_giViewport, out var sample))
        {
            fields.Message($"Awaiting GI diagnostics from the {_giViewport} viewport.");
            return;
        }
        if (Stopwatch.GetElapsedTime(sample.Received).TotalSeconds > 2)
            fields.Message("No recent data. Showing the last sample.");
        var data = sample.Data;
        fields.ReadOnlyText("Active Path", data.Path switch
        {
            GlobalIlluminationPath.WorldCache => "World-space probe cache",
            GlobalIlluminationPath.Hybrid => "Hybrid world and screen GI",
            _ => "GI inactive"
        });
        if (data.Reason != GlobalIlluminationPathReason.None)
            fields.Message(data.Reason switch
            {
                GlobalIlluminationPathReason.ProjectDisabled => "Disabled in project settings.",
                GlobalIlluminationPathReason.UnsupportedBackend => "The backend lacks the required GPU features.",
                GlobalIlluminationPathReason.MissingInputs => "Waiting for view inputs.",
                GlobalIlluminationPathReason.ResourceFailure => "GI resources could not be prepared.",
                GlobalIlluminationPathReason.Warming => "Probe cache warming up.",
                GlobalIlluminationPathReason.MissingMotion => "Waiting for valid motion inputs.",
                _ => data.Reason.ToString()
            });
        fields.ReadOnlyText("Viewport / Camera", $"{data.ViewportId} / {data.CameraId}");
        fields.ReadOnlyText("View Generation", data.ViewGeneration.ToString());
        fields.ReadOnlyText("Cache Generation", data.CacheGeneration.ToString());
        fields.ReadOnlyText("Triangles", $"{data.Triangles:N0}");
        fields.ReadOnlyText("BVH Nodes", $"{data.BvhNodes:N0}");
        fields.ReadOnlyText("Probes", $"{data.ValidProbes:N0} valid / {data.ActiveProbes:N0} active");
        fields.ReadOnlyText("Probe Updates", $"{data.DirtyProbes:N0} dirty / {data.UpdatedProbes:N0} updated");
        fields.ReadOnlyText("Rays", $"{data.Rays:N0} total / {data.RaysPerProbe:N0} per probe");
        fields.ReadOnlyText("Bounces", $"{data.Bounces:N0}");
        if (data.ScreenSteps > 0) fields.ReadOnlyText("Screen Steps", $"{data.ScreenSteps:N0}");
        fields.ReadOnlyText("History Reset", data.HistoryReset.ToString());
        fields.ReadOnlyText("Cache Update", $"{data.UpdateMilliseconds:N2} ms CPU");
    }
}
