using System;
using System.Buffers.Binary;
using System.Text.Json.Serialization;

namespace BladeProject.Assets;

/// <summary>A persistent asset GUID and an optional stable sub-asset identity.</summary>
public readonly record struct AssetReference(
    [property: JsonPropertyName("guid")] Guid Guid,
    [property: JsonPropertyName("localId")] ulong LocalId = 0)
{
    public const int NativeSize = 24;

    /// <summary>Writes canonical GUID bytes followed by a little-endian UInt64.</summary>
    public void WriteNative(Span<byte> destination)
    {
        if (destination.Length < NativeSize)
            throw new ArgumentException("An asset reference requires 24 bytes.", nameof(destination));
        if (!Guid.TryWriteBytes(destination[..16], bigEndian: true, out int written) || written != 16)
            throw new InvalidOperationException("Cannot encode the asset GUID.");
        BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(16, 8), LocalId);
    }

    public static AssetReference ReadNative(ReadOnlySpan<byte> source)
    {
        if (source.Length < NativeSize)
            throw new ArgumentException("An asset reference requires 24 bytes.", nameof(source));
        return new AssetReference(new Guid(source[..16], bigEndian: true),
            BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(16, 8)));
    }
}

public sealed record AssetRecord(
    [property: JsonPropertyName("guid")] Guid Guid,
    [property: JsonPropertyName("relativePath")] string RelativePath,
    [property: JsonPropertyName("isFolder")] bool IsFolder);
