using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using BladeEngine;

namespace BladeEditor.Projects;

internal sealed record ComputeShaderPreviewData(
    uint Width, uint Height, uint ElementSize, bool IsTexture, byte[] Bytes);

internal static class ComputeShaderPreview
{
    internal const uint MaximumDimension = 2048;
    private const int Success = 1;
    private const int SizeRequired = 2;
    private const int MaximumReadbackBytes = 32 * 1024 * 1024;

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct NativeBinding
    {
        internal byte* Name;
        internal uint Kind, Register, Space, Count, SizeInBytes, Stride, Dimension, Scalar;
    }

    internal static string BackendName(ComputeShaderBackend backend) => backend switch
    {
        ComputeShaderBackend.Dx11 => "dx11",
        ComputeShaderBackend.Dx12 => "dx12",
        ComputeShaderBackend.Vulkan => "vulkan",
        _ => throw new ArgumentOutOfRangeException(nameof(backend))
    };

    internal static unsafe ComputeShaderPreviewData Run(ComputeShaderBackend backend, ComputeShaderKernel kernel,
        ComputeShaderBinding output, uint width, uint height)
    {
        bool isTexture = output.Kind == ComputeShaderBindingKind.RwTexture;
        uint elementSize = output.Kind == ComputeShaderBindingKind.RwStructuredBuffer ? output.Stride : 4;
        if (elementSize == 0 || (ulong)width * height * elementSize > MaximumReadbackBytes)
            throw new InvalidOperationException("The output exceeds the 32 MiB preview readback limit or has no reflected element size.");

        string libraryPath = Path.Combine(AppContext.BaseDirectory, "BladeEngine.Rendering.dll");
        var library = NativeLibrary.Load(libraryPath, typeof(ComputeShaderPreview).Assembly,
            DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.SafeDirectories);
        try
        {
            if (!NativeLibrary.TryGetExport(library, "BladeCompute_Preview", out nint address))
                throw new InvalidOperationException("The installed Rendering DLL has no Compute Shader Preview entry point.");
            var preview = (delegate* unmanaged[Cdecl]<byte*, byte*, byte*, nuint, uint*, NativeBinding*, uint,
                byte*, uint, uint, byte*, nuint, nuint*, byte*, nuint, int>)address;

            string[] names = kernel.Bindings.Select(binding => binding.Name).ToArray();
            int[] offsets = new int[names.Length];
            using var strings = new MemoryStream();
            for (int i = 0; i < names.Length; i++)
            {
                offsets[i] = checked((int)strings.Length);
                strings.Write(Utf8(names[i]));
            }
            byte[] nameBytes = strings.ToArray();
            byte[] error = new byte[4096];
            uint* threads = stackalloc uint[] { kernel.ThreadsX, kernel.ThreadsY, kernel.ThreadsZ };
            NativeBinding[] bindings = new NativeBinding[kernel.Bindings.Count];
            fixed (byte* bindingNames = nameBytes, backendName = Utf8(BackendName(backend)),
                entry = Utf8(kernel.Name), outputName = Utf8(output.Name), shader = kernel.Bytecode.Span, diagnostic = error)
            fixed (NativeBinding* bindingPointer = bindings)
            {
                for (int i = 0; i < bindings.Length; i++)
                {
                    var binding = kernel.Bindings[i];
                    bindings[i] = new NativeBinding
                    {
                        Name = bindingNames + offsets[i],
                        Kind = NativeKind(binding.Kind),
                        Register = binding.Register,
                        Space = binding.Space,
                        Count = binding.Count,
                        SizeInBytes = binding.SizeInBytes,
                        Stride = binding.Stride,
                        Dimension = (uint)binding.Dimension,
                        Scalar = (uint)binding.Scalar
                    };
                }
                uint bindingCount = checked((uint)bindings.Length);
                nuint shaderSize = (nuint)kernel.Bytecode.Length;
                nuint capacity = 0;
                int status = preview(backendName, entry, shader, shaderSize, threads, bindingPointer, bindingCount,
                    outputName, width, height, null, 0, &capacity, diagnostic, (nuint)error.Length);
                if (status != SizeRequired)
                    throw PreviewError(error);
                if (capacity != (ulong)width * height * elementSize)
                    throw new InvalidDataException("The native preview readback size differs from the reflected output layout.");
                byte[] bytes = new byte[checked((int)capacity)];
                nuint written = 0;
                fixed (byte* destination = bytes)
                    status = preview(backendName, entry, shader, shaderSize, threads, bindingPointer, bindingCount,
                        outputName, width, height, destination, capacity, &written, diagnostic, (nuint)error.Length);
                if (status != Success)
                    throw PreviewError(error);
                if (written != capacity)
                    throw new InvalidDataException("The native preview returned an incomplete readback.");
                return new(width, height, elementSize, isTexture, bytes);
            }
        }
        finally { NativeLibrary.Free(library); }
    }

    private static byte[] Utf8(string value) => Encoding.UTF8.GetBytes(value + '\0');

    private static uint NativeKind(ComputeShaderBindingKind kind) => kind switch
    {
        ComputeShaderBindingKind.ConstantBuffer => 1,
        ComputeShaderBindingKind.StructuredBuffer => 2,
        ComputeShaderBindingKind.RwStructuredBuffer => 3,
        ComputeShaderBindingKind.ByteAddressBuffer => 4,
        ComputeShaderBindingKind.RwByteAddressBuffer => 5,
        ComputeShaderBindingKind.Texture => 6,
        ComputeShaderBindingKind.RwTexture => 7,
        ComputeShaderBindingKind.Sampler => 8,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static InvalidOperationException PreviewError(byte[] diagnostic)
    {
        int end = Array.IndexOf(diagnostic, (byte)0);
        string message = Encoding.UTF8.GetString(diagnostic, 0, end < 0 ? diagnostic.Length : end);
        return new InvalidOperationException(string.IsNullOrWhiteSpace(message) ? "GPU compute preview failed." : message);
    }
}
