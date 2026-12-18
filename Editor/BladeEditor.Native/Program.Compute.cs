using BladeEditor.Projects;
using BladeEngine;

namespace BladeEditor;

internal sealed partial class Program
{
    private ComputeShaderImporter? _computeImporter;
    private ComputeShaderImportResult? _computeImport;
    private ComputeShaderPreviewData? _computeOutput;
    private VirtualTextureImageSource? _computeImage;
    private ulong _computeImageId;
    private string? _computePath;
    private string _computeStatus = "";
    private ComputeShaderBackend _computeBackend = ComputeShaderBackend.Dx12;
    private int _computeKernel, _computeBinding;
    private uint _computeWidth = 257, _computeHeight = 145, _computeElement;
    private Task? _computeJob;
    private readonly CancellationTokenSource _computeLifetime = new();

    private void OpenComputeShader(string path)
    {
        var project = _document.Workspace.Project ?? throw new InvalidOperationException("Open a project first.");
        project.Assets.ValidateComputeShaderPath(path);
        _computePath = path;
        _computeBackend = Enum.Parse<ComputeShaderBackend>(_native.GraphicsApi, ignoreCase: true);
        _computeImport = null;
        _computeKernel = _computeBinding = 0;
        ClearComputeOutput();
        OpenDockPanel("compute-preview");
        StartComputeJob(compile: true);
    }

    private void DrawComputePreview(float x, float y, float width, int offset)
    {
        var fields = new InspectorFields(this);
        var project = _document.Workspace.Project;
        bool busy = _computeJob is { IsCompleted: false };
        fields.Button("Choose Asset", "Choose Compute Shader…", () =>
        {
            if (project != null && !busy &&
                WindowsDialogs.Pick(_window.Handle, "Compute Shader (*.compute)\0*.compute\0\0", project.Assets.AssetsDirectory) is { } file)
                OpenComputeShader(file);
        });
        if (_computePath != null && project != null)
        {
            fields.ReadOnlyText("Shader", Path.GetRelativePath(project.RootDirectory, _computePath));
            fields.Choice("Backend", Enum.GetValues<ComputeShaderBackend>(), () => _computeBackend, value =>
            {
                if (busy) return;
                _computeBackend = value;
                _computeImport = null;
                _computeKernel = _computeBinding = 0;
                StartComputeJob(compile: true);
            });
            if (!busy) fields.Button("Reimport", "Reimport", () => StartComputeJob(compile: true));
            if (_computeStatus.Length != 0) fields.Message(_computeStatus);
            if (_computeImport is { } result)
            {
                if (result.Asset is { Kernels.Count: > 0 } artifact)
                {
                    var kernels = artifact.Kernels;
                    var kernel = kernels[_computeKernel];
                    fields.Choice("Kernel", kernels.Select(item => item.Name).ToArray(), () => kernel.Name, name =>
                    {
                        if (busy) return;
                        _computeKernel = Array.FindIndex(kernels.ToArray(), item => item.Name == name);
                        _computeBinding = 0;
                        ClearComputeOutput();
                    });
                    var outputs = ComputeOutputs(kernel);
                    if (outputs.Length != 0)
                    {
                        fields.Choice("Output", outputs.Select(item => item.Name).ToArray(), () => outputs[_computeBinding].Name, name =>
                        {
                            if (busy) return;
                            _computeBinding = Array.FindIndex(outputs, item => item.Name == name);
                            ClearComputeOutput();
                        });
                        fields.Text("Extent", () => $"{_computeWidth} {_computeHeight}", value =>
                        {
                            string[] dimensions = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                            if (busy || dimensions.Length != 2 || !uint.TryParse(dimensions[0], out uint w) ||
                                !uint.TryParse(dimensions[1], out uint h) || w is 0 or > ComputeShaderPreview.MaximumDimension ||
                                h is 0 or > ComputeShaderPreview.MaximumDimension) return false;
                            (_computeWidth, _computeHeight) = (w, h);
                            ClearComputeOutput();
                            return true;
                        }, "Output width and height (1–2048)");
                        if (!busy) fields.Button("Dispatch", "Run Preview on GPU", () => StartComputeJob(compile: false));
                    }
                    fields.ReadOnlyText("Group Size", $"{kernel.ThreadsX} × {kernel.ThreadsY} × {kernel.ThreadsZ}");
                    foreach (var binding in kernel.Bindings)
                        fields.ReadOnlyText(binding.Name, $"{binding.Kind}, register {binding.Register}, space {binding.Space}");
                }
                foreach (var diagnostic in result.Diagnostics) fields.Message(diagnostic.ToString(), multiline: true);
            }
            if (_computeOutput is { } data)
            {
                uint count = data.Width * data.Height;
                fields.Number("Inspect Element", () => _computeElement, value =>
                {
                    if (value < 0 || value >= count || value != Math.Truncate(value)) return false;
                    _computeElement = (uint)value;
                    return true;
                });
                int index = (int)(_computeElement * data.ElementSize);
                fields.ReadOnlyText("Bytes", Convert.ToHexString(data.Bytes.AsSpan(index, (int)Math.Min(16, data.ElementSize))));
            }
        }
        float next = DrawFieldRows(fields, x, y, width, offset);
        if (_computeImage is { } image)
        {
            float w = Math.Min(width, image.Width);
            float h = w * image.Height / image.Width;
            if (_panelClip is { } clip && h > clip.Bottom - next)
            {
                h = clip.Bottom - next;
                w = h * image.Width / image.Height;
            }
            if (ClipRow(x, next, ref w, h)) _window.PaintImage(_computeImageId, x, next, w, h, image);
        }
    }

    private static ComputeShaderBinding[] ComputeOutputs(ComputeShaderKernel kernel) =>
        kernel.Bindings.Where(binding => binding.Kind is ComputeShaderBindingKind.RwTexture or
            ComputeShaderBindingKind.RwStructuredBuffer or ComputeShaderBindingKind.RwByteAddressBuffer).ToArray();

    private void StartComputeJob(bool compile)
    {
        if (_computeJob is { IsCompleted: false } || _computePath is not { } path) return;
        _computeJob = ExecuteComputeJob(path, compile);
    }

    private async Task ExecuteComputeJob(string path, bool compile)
    {
        var backend = _computeBackend;
        ClearComputeOutput();
        _computeStatus = compile ? "Compiling…" : "Running preview…";
        _dirty = true;
        try
        {
            if (compile)
            {
                _computeImporter ??= new ComputeShaderImporter();
                var result = await _computeImporter.ReimportAsync(path, backend, _computeLifetime.Token);
                if (_computePath != path) return;
                _computeImport = result;
                _computeKernel = _computeBinding = 0;
                _computeStatus = result.Succeeded ? $"Compiled {result.Asset!.Kernels.Count} kernel(s)." :
                    result.UsingLastKnownGood ? "Using the last successful compilation." : "Compilation failed.";
            }
            else if (_computeImport?.Asset is { } asset)
            {
                var kernel = asset.Kernels[_computeKernel];
                var output = ComputeOutputs(kernel)[_computeBinding];
                uint width = _computeWidth, height = _computeHeight;
                var data = await Task.Run(() => ComputeShaderPreview.Run(backend, kernel, output, width, height), _computeLifetime.Token);
                if (_computePath != path) return;
                _computeOutput = data;
                _computeStatus = $"{output.Name}   {data.Width} × {data.Height}   {data.Bytes.Length:N0} bytes";
                if (!data.IsTexture) return;
                float scale = Math.Min(1, 512f / Math.Max(data.Width, data.Height));
                int w = Math.Max(1, (int)(data.Width * scale)), h = Math.Max(1, (int)(data.Height * scale));
                var pixels = new byte[w * h * 4];
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        int source = 4 * (int)((ulong)y * data.Height / (uint)h * data.Width + (ulong)x * data.Width / (uint)w);
                        data.Bytes.AsSpan(source, 4).CopyTo(pixels.AsSpan(4 * (y * w + x)));
                    }
                _computeImage = new VirtualTextureImageSource(w, h, pixels);
                _computeImageId = ++_thumbnailId;
            }
        }
        catch (OperationCanceledException) when (_computeLifetime.IsCancellationRequested) { }
        catch (Exception error) { _computeStatus = error.Message; }
        finally { _dirty = true; }
    }

    private void ClearComputeOutput()
    {
        _computeElement = 0;
        _computeOutput = null;
        _computeImage = null;
    }
}
