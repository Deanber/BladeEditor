using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BladeEngine;

public enum ComputeShaderBackend { Dx11, Dx12, Vulkan }
public enum ComputeShaderBindingKind
{
    ConstantBuffer, StructuredBuffer, RwStructuredBuffer, ByteAddressBuffer, RwByteAddressBuffer, Texture, RwTexture, Sampler
}
public enum ComputeShaderDimension
{
    Unknown, Texture1D, Texture1DArray, Texture2D, Texture2DArray, Texture2DMultisampled, Texture2DMultisampledArray,
    Texture3D, TextureCube, TextureCubeArray
}
public enum ComputeShaderScalar { Unknown, Float, UInt, Int }

public sealed record ComputeShaderBinding(string Name, ComputeShaderBindingKind Kind, uint Register, uint Space, uint Count,
    uint SizeInBytes, uint Stride, ComputeShaderDimension Dimension, ComputeShaderScalar Scalar);

public sealed record ComputeShaderKernel(string Name, uint ThreadsX, uint ThreadsY, uint ThreadsZ,
    IReadOnlyList<ComputeShaderBinding> Bindings, ReadOnlyMemory<byte> Bytecode);

public sealed record ComputeShaderArtifact(ComputeShaderBackend Backend, string Source, string SourceFingerprint,
    IReadOnlyList<ComputeShaderKernel> Kernels);

public sealed record ComputeShaderDiagnostic(string Code, string Message, string Path, int Line, int Column,
    ComputeShaderBackend Backend, string? Kernel = null, bool IsWarning = false)
{
    public override string ToString()
    {
        string stage = Kernel is null ? Backend.ToString() : $"{Backend}/{Kernel}";
        string severity = IsWarning ? "warning" : "error";
        return $"{Path}({Line},{Column}): {severity} {Code}: [{stage}] {Message}";
    }
}

public sealed record ComputeShaderImportResult(ComputeShaderArtifact? Asset, IReadOnlyList<ComputeShaderDiagnostic> Diagnostics,
    IReadOnlyList<string> Dependencies)
{
    public bool Succeeded => Asset is not null && Diagnostics.All(diagnostic => diagnostic.IsWarning);
    public bool UsingLastKnownGood => Asset is not null && !Succeeded;
}

/// <summary>Compiles one asset revision atomically for each backend and retains the last runnable revision.</summary>
public sealed class ComputeShaderImporter
{
    private static readonly StringComparer Paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly Regex FxcDiagnostic = new(
        @"^(.*)\((\d+)(?:,(\d+)(?:-\d+)?)?\):\s*(error|warning)\s*(\w*)\s*:\s*(.*)$", RegexOptions.CultureInvariant);
    private static readonly Regex DxcDiagnostic = new(
        @"^(.*):(\d+):(\d+):\s*(error|warning|fatal error):\s*(.*)$", RegexOptions.CultureInvariant);

    private readonly string _nativeCompiler;
    private readonly string _intermediateDirectory;
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<ComputeShaderBackend, State>> _states = new(Paths);

    public ComputeShaderImporter(string? nativeCompilerPath = null, string? intermediateDirectory = null)
    {
        _nativeCompiler = Path.GetFullPath(nativeCompilerPath ?? Path.Combine(
            AppContext.BaseDirectory, "Tools", "ShaderLab", "BladeShaderCompilerNative.exe"));
        _intermediateDirectory = Path.GetFullPath(intermediateDirectory ?? Path.GetTempPath());
    }

    public Task<ComputeShaderImportResult> RefreshAsync(string path, ComputeShaderBackend backend,
        CancellationToken cancellationToken = default)
        => RefreshAsync(path, backend, force: false, cancellationToken);

    public Task<ComputeShaderImportResult> ReimportAsync(string path, ComputeShaderBackend backend,
        CancellationToken cancellationToken = default)
        => RefreshAsync(path, backend, force: true, cancellationToken);

    private Task<ComputeShaderImportResult> RefreshAsync(string path, ComputeShaderBackend backend, bool force,
        CancellationToken cancellationToken)
    {
        string target = backend switch
        {
            ComputeShaderBackend.Dx11 => "dx11",
            ComputeShaderBackend.Dx12 => "dx12",
            ComputeShaderBackend.Vulkan => "vulkan",
            _ => throw new ArgumentOutOfRangeException(nameof(backend))
        };
        string assetPath = Path.GetFullPath(path);
        var byBackend = _states.GetOrAdd(assetPath, _ => new());
        State state = byBackend.GetOrAdd(backend, _ => new());
        return Task.Run(async () =>
        {
            await state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try { return await ImportAsync(assetPath, backend, target, state, force, cancellationToken).ConfigureAwait(false); }
            finally { state.Gate.Release(); }
        }, cancellationToken);
    }

    private async Task<ComputeShaderImportResult> ImportAsync(string path, ComputeShaderBackend backend, string target,
        State state, bool force, CancellationToken cancellationToken)
    {
        var dependencies = new HashSet<string>(Paths);
        var diagnostics = new List<ComputeShaderDiagnostic>();
        string? kernelName = null;
        string? fingerprint = null;
        string? compilerVersion = null;
        ComputeShaderArtifact? candidate = null;
        try
        {
            ComputeShaderAsset source = ComputeShaderAsset.Load(path, dependency => dependencies.Add(dependency));
            cancellationToken.ThrowIfCancellationRequested();
            fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                string.Join('\n', source.Kernels) + "\n" + source.Source)));
            compilerVersion = FileRevision(_nativeCompiler);
            if (compilerVersion is null)
                throw new FileNotFoundException($"BladeShaderCompilerNative.exe was not found at '{_nativeCompiler}'.");
            if (backend == ComputeShaderBackend.Vulkan)
            {
                string directory = Path.GetDirectoryName(_nativeCompiler)!;
                compilerVersion += $"|{FileRevision(Path.Combine(directory, "dxcompiler.dll"))}|{FileRevision(Path.Combine(directory, "dxil.dll"))}";
            }
            if (!force && state.Fingerprint == fingerprint && state.CompilerVersion == compilerVersion && state.Result is { } cached)
            {
                if (dependencies.SetEquals(cached.Dependencies)) return cached;
                return state.Result = cached with { Dependencies = ReadDependencies(dependencies) };
            }

            Directory.CreateDirectory(_intermediateDirectory);
            string work = Path.Combine(_intermediateDirectory, "blade-compute-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            try
            {
                string input = Path.Combine(work, "source.hlsl");
                await File.WriteAllTextAsync(input, source.Source, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
                var kernels = new List<ComputeShaderKernel>(source.Kernels.Count);
                for (int index = 0; index < source.Kernels.Count; index++)
                {
                    string entry = source.Kernels[index];
                    kernelName = entry;
                    string artifact = Path.Combine(work, "kernel-" + index + ".bin");
                    var (exitCode, messages) = await CompileAsync(path, input, target, entry, artifact, cancellationToken).ConfigureAwait(false);
                    var reported = ReadDiagnostics(messages, path, backend, entry).Distinct().ToArray();
                    diagnostics.AddRange(reported);
                    if (exitCode != 0)
                    {
                        if (!reported.Any(diagnostic => !diagnostic.IsWarning))
                        {
                            string detail = string.Join(' ', messages.Split(['\r', '\n', '\0'], StringSplitOptions.RemoveEmptyEntries).Take(4));
                            diagnostics.Add(new("BSC1201", $"Native compiler exited with code {exitCode}. {detail}".TrimEnd(),
                                path, 1, 1, backend, entry));
                        }
                        continue;
                    }
                    if (reported.All(diagnostic => diagnostic.IsWarning))
                        kernels.Add(await ReadKernelAsync(entry, artifact, cancellationToken).ConfigureAwait(false));
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (kernels.Count == source.Kernels.Count)
                    candidate = new(backend, source.Source, fingerprint, kernels.AsReadOnly());
            }
            finally
            {
                try { Directory.Delete(work, recursive: true); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (ShaderLabParseException error)
        {
            var diagnostic = error.Diagnostic;
            diagnostics.Add(new(diagnostic.Code, diagnostic.Message, diagnostic.SourcePath ?? path,
                diagnostic.Line, diagnostic.Column, backend));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception or JsonException or KeyNotFoundException
            or FormatException or OverflowException)
        {
            diagnostics.Add(new("BSC1202", error.Message, path, 1, 1, backend, kernelName));
            // Retry I/O and tooling errors even when source text remains unchanged.
            fingerprint = null;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (candidate is not null) state.LastKnownGood = candidate;
        state.Fingerprint = fingerprint;
        state.CompilerVersion = compilerVersion;
        return state.Result = new(state.LastKnownGood, diagnostics.AsReadOnly(), ReadDependencies(dependencies));
    }

    private async Task<(int ExitCode, string Messages)> CompileAsync(string source, string input, string target,
        string entry, string artifact, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(_nativeCompiler)
        {
            WorkingDirectory = Path.GetDirectoryName(source)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string argument in new[] { "--input", input, "--source", source, "--target", target,
            "--stage", "compute", "--entry", entry, "--artifact", artifact })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("Could not start the native shader compiler.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            await process.WaitForExitAsync().ConfigureAwait(false);
            throw;
        }
        return (process.ExitCode, (await stdout.ConfigureAwait(false)) + "\n" + (await stderr.ConfigureAwait(false)));
    }

    private static async Task<ComputeShaderKernel> ReadKernelAsync(string entry, string artifact, CancellationToken cancellationToken)
    {
        byte[] objectCode = await File.ReadAllBytesAsync(artifact, cancellationToken).ConfigureAwait(false);
        if (objectCode.Length < 4) throw new InvalidDataException("The compiler returned empty compute bytecode.");
        using var stream = File.OpenRead(artifact + ".json");
        using var metadata = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        var root = metadata.RootElement;
        uint[] threads = root.GetProperty("threads").EnumerateArray().Select(value => value.GetUInt32()).ToArray();
        if (threads.Length != 3 || threads.Any(value => value is 0 or > 1024) ||
            (ulong)threads[0] * threads[1] * threads[2] > 1024)
            throw new InvalidDataException("The compiler returned invalid compute thread-group dimensions.");

        var bindings = new List<ComputeShaderBinding>();
        foreach (JsonElement value in root.GetProperty("bindings").EnumerateArray())
        {
            string name = value.GetProperty("name").GetString() ?? "";
            uint register = value.GetProperty("binding").GetUInt32();
            uint space = value.GetProperty("set").GetUInt32();
            uint count = value.GetProperty("count").GetUInt32();
            if (name.Length == 0 || count == 0)
                throw new InvalidDataException("The compiler returned an invalid compute resource binding.");
            bindings.Add(new(name, ParseEnum<ComputeShaderBindingKind>(value.GetProperty("type")), register, space, count,
                value.GetProperty("byteSize").GetUInt32(), value.GetProperty("stride").GetUInt32(),
                ReadDimension(value.GetProperty("dimension")),
                ParseEnum<ComputeShaderScalar>(value.GetProperty("scalar"), allowEmpty: true)));
        }
        return new(entry, threads[0], threads[1], threads[2], bindings.AsReadOnly(), objectCode);
    }

    private static ComputeShaderDimension ReadDimension(JsonElement value) => value.GetString() switch
    {
        "texture2DMS" => ComputeShaderDimension.Texture2DMultisampled,
        "texture2DMSArray" => ComputeShaderDimension.Texture2DMultisampledArray,
        _ => ParseEnum<ComputeShaderDimension>(value, allowEmpty: true)
    };

    private static T ParseEnum<T>(JsonElement value, bool allowEmpty = false) where T : struct, Enum
    {
        string? text = value.GetString();
        if (allowEmpty && text == "") return default;
        if (text is not null && Enum.TryParse<T>(text, ignoreCase: true, out var result) && Enum.IsDefined(result))
            return result;
        throw new InvalidDataException($"The compiler returned unsupported {typeof(T).Name} '{text}'.");
    }

    private static IEnumerable<ComputeShaderDiagnostic> ReadDiagnostics(string messages, string path, ComputeShaderBackend backend,
        string kernel)
    {
        foreach (string raw in messages.Split(['\r', '\n', '\0']))
        {
            string line = raw.Trim();
            Match fxc = FxcDiagnostic.Match(line);
            if (fxc.Success)
            {
                yield return new(fxc.Groups[5].Value.Length == 0 ? "BSC1203" : fxc.Groups[5].Value, fxc.Groups[6].Value,
                    DiagnosticPath(fxc.Groups[1].Value, path), Position(fxc.Groups[2].Value), Position(fxc.Groups[3].Value),
                    backend, kernel, fxc.Groups[4].Value == "warning");
                continue;
            }
            Match dxc = DxcDiagnostic.Match(line);
            if (dxc.Success)
                yield return new("BSC1203", dxc.Groups[5].Value, DiagnosticPath(dxc.Groups[1].Value, path),
                    Position(dxc.Groups[2].Value), Position(dxc.Groups[3].Value), backend, kernel,
                    dxc.Groups[4].Value == "warning");
        }
    }

    private static string DiagnosticPath(string compilerPath, string fallback)
        => string.IsNullOrWhiteSpace(compilerPath) || compilerPath == "hlsl.hlsl" ? fallback : compilerPath;

    private static int Position(string text)
        => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value) ? Math.Max(value, 1) : 1;

    private static IReadOnlyList<string> ReadDependencies(HashSet<string> dependencies)
        => Array.AsReadOnly(dependencies.Order(Paths).ToArray());

    private static string? FileRevision(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? $"{file.Length}/{file.LastWriteTimeUtc.Ticks}" : null;
    }

    private sealed class State
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public string? Fingerprint { get; set; }
        public string? CompilerVersion { get; set; }
        public ComputeShaderArtifact? LastKnownGood { get; set; }
        public ComputeShaderImportResult? Result { get; set; }
    }
}
