using BladeEditor.Extensibility;
using BladeEditor.Projects;
using BladeEngine;
using BladeEngine.Modules;

namespace BladeEditor;

internal sealed partial class Program
{
    private static readonly GameRuntimeModule PlayerRuntime = new();
    private string? _selectedSettingsTag;
    private string? _selectedGraphicsApi;

    private void RequireEditableProject(EditorProject project)
    {
        if (!CanEditProjectSettings || _document.Workspace.Project != project)
            throw new InvalidOperationException("Open the project in Edit mode and wait for script compilation.");
    }

    private void SaveEditorProjectSettings(EditorProject project, ProjectSettings settings)
    {
        RequireEditableProject(project);
        _document.Workspace.SaveProjectSettings(settings);
    }

    private void DrawPlayerSettings(IInspectorFields fields)
    {
        var project = _document.Workspace.Project!;
        DrawPlayerIdentity(fields, project);
        fields.Header("Runtime");
        fields.Choice("Play Runtime", new[] { PlayerRuntime.DisplayName },
            () => project.Settings.PlayRuntimeId == PlayerRuntime.Id ? PlayerRuntime.DisplayName : project.Settings.PlayRuntimeId,
            _ => SaveEditorProjectSettings(project, project.Settings with { PlayRuntimeId = PlayerRuntime.Id }));
        fields.Choice("New Scene Precision", Enum.GetValues<TransformPrecision>(),
            () => project.Settings.NewScenePrecision,
            value => SaveEditorProjectSettings(project, project.Settings with { NewScenePrecision = value }));
        fields.Number("Target Frame Rate", () => project.Settings.TargetFrameRate, value =>
        {
            if (value != Math.Truncate(value) ||
                value is < RuntimeLaunchRequest.MinTargetFrameRate or > RuntimeLaunchRequest.MaxTargetFrameRate)
                return false;
            SaveEditorProjectSettings(project, project.Settings with { TargetFrameRate = (int)value });
            return true;
        }, $"Enter a whole number from {RuntimeLaunchRequest.MinTargetFrameRate} to {RuntimeLaunchRequest.MaxTargetFrameRate}.");
        fields.Message($"0 = unlimited. Maximum {RuntimeLaunchRequest.MaxTargetFrameRate} FPS.");
        fields.Message("Changes apply to new scenes and the next Play session.");

        fields.Header("Initial Window");
        fields.Message("Client size in pixels. Rebuild the desktop Player to apply.");
        string hint = $"Enter a whole number from 1 to {InitialWindowSettings.MaxDimension}.";
        fields.Number("Window Width", () => project.Settings.InitialWindow.Width,
            value => SetDimension(value, (window, pixels) => window with { Width = pixels }), hint);
        fields.Number("Window Height", () => project.Settings.InitialWindow.Height,
            value => SetDimension(value, (window, pixels) => window with { Height = pixels }), hint);
        fields.Toggle("Borderless", () => project.Settings.InitialWindow.Borderless,
            value => SaveWindow(project.Settings.InitialWindow with { Borderless = value }));

        fields.Header("Scripting");
        fields.Choice("Scripting Backend", Enum.GetValues<PlayerScriptingBackend>(),
            () => project.Settings.ScriptingBackend,
            value => SaveEditorProjectSettings(project, project.Settings with { ScriptingBackend = value }));
        fields.Message("Managed Player and scripted Page builds only. Play uses JIT. Native C++ builds are unchanged.", multiline: true);
        fields.Message("AOT requires the x64 C++ toolchain and AOT-compatible scripts and plugins.", multiline: true);

        fields.Header("Package Protection");
        fields.Message("Windows builds encrypt files in Player.bladebundle. JIT builds also rename eligible private C# methods. Automatic builds unlock themselves.", multiline: true);
        if (project.ManagedPlayer != null)
        {
            fields.Toggle("Stream Player Assets", () => project.Settings.StreamPlayerAssets,
                value => SaveEditorProjectSettings(project, project.Settings with { StreamPlayerAssets = value }));
            fields.Message("Enable for custom managed Players using AssetFiles streams. Direct file paths require extraction.", multiline: true);
        }
        fields.ReadOnlyText("Build Key", () => project.Settings.PlayerKeyId is { } id ? id[..12] : "Automatic");
        fields.Button("Generate Key", "Generate & Save…", () => ConfigureKey(true));
        fields.Button("Import Key", "Import Build Key…", () => ConfigureKey(false));
        fields.Message("Keep the build key private. Each protected build needs its own unlock key. Build and Run supplies it automatically.", multiline: true);
        fields.Button("Existing Package", "Export Unlock…", () =>
        {
            if (WindowsDialogs.Pick(_window.Handle, "Player bundle (*.bladebundle)\0*.bladebundle\0\0") is { } file)
                ExportPlayerUnlock(project, Path.GetDirectoryName(file)!);
        });
        if (project.Settings.PlayerKeyId != null)
            fields.Button("Remove Key", "Use Automatic Only…", () =>
            {
                if (WindowsDialogs.Confirm(_window.Handle, "Allow future packages to launch without an external key?"))
                    SaveEditorProjectSettings(project, project.Settings with { PlayerKeyId = null });
            });

        void ConfigureKey(bool generate)
        {
            RequireEditableProject(project);
            string? path = WindowsDialogs.Pick(_window.Handle, "Private build key (*.bladebuildkey)\0*.bladebuildkey\0\0",
                extension: "bladebuildkey", save: generate);
            if (path == null) return;
            string id = PlayerKeys.Configure(project.RootDirectory, path, generate);
            SaveEditorProjectSettings(project, project.Settings with { PlayerKeyId = id });
        }

        void SaveWindow(InitialWindowSettings window) =>
            SaveEditorProjectSettings(project, project.Settings with { InitialWindow = window });

        bool SetDimension(double value, Func<InitialWindowSettings, int, InitialWindowSettings> update)
        {
            if (!InitialWindowSettings.ValidDimension(value)) return false;
            SaveWindow(update(project.Settings.InitialWindow, (int)value));
            return true;
        }
    }

    private readonly Dictionary<bool, (string Path, DateTime Stamp, ProjectImage? Image)> _playerPreviews = [];

    private void DrawPlayerIdentity(IInspectorFields fields, EditorProject project)
    {
        fields.Header("Product");
        fields.Text("Project Name", () => project.Settings.DisplayName(project.Name), value =>
        {
            if (!ProjectSettings.ValidName(value)) return false;
            SaveEditorProjectSettings(project, project.Settings with { ProductName = value.Trim() });
            return true;
        }, "Player display name. Clear to use the project name.");
        fields.Text("Company Name", () => project.Settings.CompanyName, value =>
        {
            if (!ProjectSettings.ValidName(value)) return false;
            SaveEditorProjectSettings(project, project.Settings with { CompanyName = value.Trim() });
            return true;
        }, "Company or publisher");
        fields.Text("Version", () => project.Settings.Version, value =>
        {
            if (!ProjectSettings.ValidVersion(value.Trim())) return false;
            SaveEditorProjectSettings(project, project.Settings with { Version = value.Trim() });
            return true;
        }, "Use 2 to 4 numbers from 0 to 65535, e.g. 1.0.0.");
        fields.Button("Player Icon", "Choose .ico…", () => SelectImage(icon: true));
        if (project.Settings.UsePlayerIcon)
        {
            Preview(icon: true);
            fields.Button("Remove Icon", "Use Default", () =>
                SaveEditorProjectSettings(project, project.Settings with { UsePlayerIcon = false }));
        }

        fields.Header("Startup Logo");
        fields.Toggle("Show Startup Logo", () => project.Settings.ShowStartupLogo, enabled =>
        {
            if (enabled && !File.Exists(PlayerBranding.ImagePath(project.RootDirectory, false))) SelectImage(icon: false);
            else SaveEditorProjectSettings(project, project.Settings with { ShowStartupLogo = enabled });
        });
        fields.Button("Logo Image", "Choose PNG or JPG…", () => SelectImage(icon: false));
        if (project.Settings.ShowStartupLogo) Preview(icon: false);
        fields.Number("Duration (seconds)", () => project.Settings.StartupLogoSeconds, value =>
        {
            if (!ProjectSettings.ValidLogoSeconds(value)) return false;
            SaveEditorProjectSettings(project, project.Settings with { StartupLogoSeconds = value });
            return true;
        }, "Enter 0.5 to 10 seconds.");
        if (project.Settings.ShowStartupLogo)
            fields.Button("Preview", "Play Logo", () =>
            {
                var branding = new PlayerBranding(project.RootDirectory, project.Name, project.Settings);
                BladeEngine.Packaging.PlayerSplash.Show(branding.Metadata, branding.Logo);
            });
        fields.Message("Images are copied to ProjectSettings/Branding. Rebuild to apply changes.", multiline: true);

        void SelectImage(bool icon)
        {
            RequireEditableProject(project);
            string filter = icon ? "Windows icon (*.ico)\0*.ico\0\0" : "Startup logo (*.png, *.jpg, *.jpeg)\0*.png;*.jpg;*.jpeg\0\0";
            if (WindowsDialogs.Pick(_window.Handle, filter) is not { } path) return;
            PlayerBranding.Import(project.RootDirectory, path, icon);
            _playerPreviews.Remove(icon);
            SaveEditorProjectSettings(project, icon ? project.Settings with { UsePlayerIcon = true }
                : project.Settings with { ShowStartupLogo = true });
        }

        void Preview(bool icon)
        {
            string path = PlayerBranding.ImagePath(project.RootDirectory, icon);
            DateTime stamp = File.GetLastWriteTimeUtc(path);
            if (!_playerPreviews.TryGetValue(icon, out var cached) || cached.Path != path || cached.Stamp != stamp)
            {
                ProjectImage? image = null;
                try { image = new(++_thumbnailId, AssetImages.Decode(path, 256, 256 * 256 * 4, still: false)); }
                catch (IOException) { }
                _playerPreviews[icon] = cached = (path, stamp, image);
            }
            if (cached.Image is { } preview && fields is InspectorFields rows)
                rows.ImagePreview(preview.Pixels, preview.Id, icon ? 64 : 120);
            else fields.Message("Preview unavailable. Check the image in ProjectSettings/Branding.");
        }
    }

    private void ExportPlayerUnlock(EditorProject project, string package)
    {
        if (WindowsDialogs.Pick(_window.Handle, "Build unlock key (*.bladeunlock)\0*.bladeunlock\0\0",
            extension: "bladeunlock", save: true) is not { } file) return;
        PlayerKeys.Export(project.RootDirectory, package, file);
        _status = "Build unlock key saved. Keep it separate from the package.";
    }

    private void DrawTagAndLayerSettings(IInspectorFields fields)
    {
        var project = _document.Workspace.Project!;
        var tags = project.Settings.TagNames;
        string selected = _selectedSettingsTag is { } tag && tags.Contains(tag) ? tag : tags[0];
        fields.Header("Tags");
        fields.Choice("Selected Tag", tags, () => selected, value => _selectedSettingsTag = value);
        fields.Button("Add Tag", "Add Tag…", () => EditText("New tag", "", value =>
        {
            SaveEditorProjectSettings(project, project.Settings with { TagNames = [.. project.Settings.TagNames, value] });
            _selectedSettingsTag = value;
        }));
        if (!ProjectSettings.DefaultTagNames.Contains(selected, StringComparer.Ordinal))
        {
            fields.Button("Remove Tag", $"Remove {selected}", () =>
            {
                SaveEditorProjectSettings(project, project.Settings with
                {
                    TagNames = project.Settings.TagNames.Where(name => name != selected).ToArray()
                });
                _selectedSettingsTag = null;
            });
        }
        else fields.Message("Built-in tags cannot be removed.");
        fields.Message("Removing a tag keeps existing scene values.");
        // A comma in a tag name cannot round-trip through the bulk editor.
        if (!tags.Any(name => name.Contains(',')))
            fields.Text("All Tags", () => string.Join(", ", project.Settings.TagNames), value =>
            {
                var names = value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                SaveEditorProjectSettings(project, project.Settings with { TagNames = names });
                return true;
            }, "Comma-separated, case-sensitive tags including built-in tags");

        fields.Header("Layers");
        for (int index = 0; index < ProjectSettings.LayerCount; ++index)
        {
            int slot = index;
            fields.Text($"Layer {slot}", () => project.Settings.LayerNames[slot], value =>
            {
                RequireEditableProject(project);
                _document.Workspace.SetLayerName(slot, value.Trim());
                return true;
            }, $"Layer {slot} name");
        }
    }

    private void DrawGraphicsApiSettings(IInspectorFields fields)
    {
        var project = _document.Workspace.Project!;
        fields.ReadOnlyText("Active", ProjectGraphicsApis.DisplayName(_native.GraphicsApi));
        fields.Message("Changes take effect on the next launch.");
        string[]? order;
        try { order = ProjectGraphicsApis.Read(project.RootDirectory); }
        catch (InvalidDataException error)
        {
            fields.Message(error.Message);
            fields.Button("Automatic", "Restore Automatic Priority", () => Save(null));
            return;
        }
        fields.Toggle("Auto Graphics API", () => order == null,
            automatic => Save(automatic ? null : ProjectGraphicsApis.Available));
        if (order == null)
        {
            fields.ReadOnlyText("Priority", "Automatic");
            return;
        }

        fields.Header("Windows Graphics APIs");
        fields.Message("APIs are tried in order unless --backend overrides it.");
        fields.Text("Priority", () => string.Join(" ", order), value =>
        {
            Save(value.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            return true;
        }, "Windows graphics API priority (dx12 vulkan dx11)");
        int index = Math.Max(0, Array.IndexOf(order, _selectedGraphicsApi));
        string selected = order[index];
        string label = ProjectGraphicsApis.DisplayName(selected);
        fields.Choice("Selected API", order, () => selected, api => _selectedGraphicsApi = api);
        if (index > 0)
            fields.Button("Move Up", $"Move {label} Up", () => Move(index - 1));
        if (index + 1 < order.Length)
            fields.Button("Move Down", $"Move {label} Down", () => Move(index + 1));
        if (order.Length > 1)
            fields.Button("Remove API", $"Remove {label}", () => Save(order.Where(api => api != selected).ToArray()));
        foreach (string api in ProjectGraphicsApis.Available.Except(order))
            fields.Button("Add API", $"Add {ProjectGraphicsApis.DisplayName(api)}", () =>
            {
                Save([.. order, api]);
                _selectedGraphicsApi = api;
            });

        void Move(int next)
        {
            var updated = order.ToArray();
            (updated[index], updated[next]) = (updated[next], updated[index]);
            Save(updated);
            _selectedGraphicsApi = selected;
        }

        void Save(IReadOnlyList<string>? apis)
        {
            RequireEditableProject(project);
            ProjectGraphicsApis.Save(project.RootDirectory, apis);
            _status = "Graphics API priority saved for the next launch.";
        }
    }
}
