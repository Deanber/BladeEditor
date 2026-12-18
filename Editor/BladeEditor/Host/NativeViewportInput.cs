using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace BladeEditor;

/// <summary>Owns a native input context; attachment and destruction use the HWND owner thread.</summary>
internal sealed class NativeViewportInput : IDisposable
{
    internal delegate bool LegacyInputSink(uint type, ReadOnlySpan<byte> payload);
    internal const int FrameBytes = 184, EventBytes = 56, EventCapacity = 256;
    internal nint Handle { get; private set; }
    internal NativeViewportInput(nint window)
    {
        Handle = Create();
        if (Handle == 0 || Attach(Handle, window) == 0)
        {
            string error = Marshal.PtrToStringUTF8(GetLastError()) ?? "Cannot attach native viewport input.";
            Dispose();
            throw new InvalidOperationException(error);
        }
    }
    public void Dispose()
    {
        if (Handle == 0) return;
        Destroy(Handle);
        Handle = 0;
    }

    // The simple Editor host still exposes messages 17/18. Capture remains in
    // Runtime; this owner-thread consumer drains one batch without event arrays.
    internal static bool DrainLegacy(nint context, LegacyInputSink sink, int display = 0,
        Action? beginBatch = null, Action? endBatch = null)
    {
        if (context == 0) return true;
        Span<byte> frame = stackalloc byte[FrameBytes];
        Span<byte> events = stackalloc byte[EventCapacity * EventBytes];
        if (ReadFrame(context, ref frame[0], FrameBytes, ref events[0], EventCapacity, out uint count) == 0)
            throw new InvalidOperationException(Marshal.PtrToStringUTF8(GetLastError()) ?? "Cannot read native viewport input.");
        return DispatchLegacyBatch(frame, events, count, sink, display, beginBatch, endBatch);
    }

    internal static bool CancelLegacy(nint context, LegacyInputSink sink, Action beginBatch, Action endBatch)
    {
        if (context == 0) return true;
        Span<byte> frame = stackalloc byte[FrameBytes];
        Span<byte> events = stackalloc byte[EventCapacity * EventBytes];
        if (ReadFrame(context, ref frame[0], FrameBytes, ref events[0], EventCapacity, out _) == 0)
            throw new InvalidOperationException(Marshal.PtrToStringUTF8(GetLastError()) ?? "Cannot cancel native viewport input.");
        for (int i = 0; i < 4; ++i)
        {
            ulong held = BinaryPrimitives.ReadUInt64LittleEndian(frame[(24 + i * 8)..]);
            ulong released = BinaryPrimitives.ReadUInt64LittleEndian(frame[(88 + i * 8)..]);
            BinaryPrimitives.WriteUInt64LittleEndian(frame[(88 + i * 8)..], held | released);
        }
        BinaryPrimitives.WriteUInt32LittleEndian(frame[172..], 0);
        events[..EventBytes].Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(events, 6);
        frame.Slice(16, 8).CopyTo(events[24..]);
        return DispatchLegacyBatch(frame, events, 1, sink, beginBatch: beginBatch, endBatch: endBatch);
    }

    internal static bool DispatchLegacyBatch(ReadOnlySpan<byte> frame, ReadOnlySpan<byte> events, uint count,
        LegacyInputSink sink, int display = 0, Action? beginBatch = null, Action? endBatch = null)
    {
        if ((beginBatch is null) != (endBatch is null)) throw new ArgumentException("Both legacy batch boundaries are required.");
        ValidateBatch(frame, events, count, sink);
        bool pending = BinaryPrimitives.ReadUInt32LittleEndian(frame[172..]) != 0;
        for (int i = 0; i < count && !pending; ++i)
        {
            var source = events.Slice(i * EventBytes, EventBytes);
            uint kind = BinaryPrimitives.ReadUInt32LittleEndian(source);
            pending = kind <= 9 && !(kind == 4 && (BinaryPrimitives.ReadUInt32LittleEndian(source[20..]) & 8) != 0);
        }
        for (int i = 0; i < 4 && !pending; ++i)
            pending = BinaryPrimitives.ReadUInt64LittleEndian(frame[(88 + i * 8)..]) != 0;
        if (!pending) return true;
        beginBatch?.Invoke();
        try { return DispatchLegacy(frame, events, count, sink, display); }
        finally { endBatch?.Invoke(); }
    }

    internal static bool DispatchLegacy(ReadOnlySpan<byte> frame, ReadOnlySpan<byte> events, uint count,
        LegacyInputSink sink, int display = 0)
    {
        ValidateBatch(frame, events, count, sink);
        Span<byte> payload = stackalloc byte[24];
        Span<ulong> released = stackalloc ulong[4];
        released.Clear();
        if (BinaryPrimitives.ReadUInt32LittleEndian(frame[172..]) != 0)
        {
            payload.Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(payload, 6);
            if (!sink(17, payload)) return false;
        }
        for (int i = 0; i < count; ++i)
        {
            var source = events.Slice(i * EventBytes, EventBytes);
            uint kind = BinaryPrimitives.ReadUInt32LittleEndian(source);
            // The old UI message has only a vertical scroll value.
            if (kind <= 8 && !(kind == 4 && (BinaryPrimitives.ReadUInt32LittleEndian(source[20..]) & 8) != 0))
            {
                source[..24].CopyTo(payload);
                if (kind == 0) BinaryPrimitives.WriteInt32LittleEndian(payload[12..], display);
                if (!sink(17, payload)) return false;
            }
            if (kind is not (7 or 9)) continue;
            int key = LegacyKey(BinaryPrimitives.ReadInt32LittleEndian(source[12..]));
            if (key is < 0 or >= 256) continue;
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(source[20..]);
            if (kind == 9) released[key / 64] |= 1UL << (key % 64);
            int action = kind == 9 ? 1 : (flags & 4) != 0 ? 2 : 0;
            BinaryPrimitives.WriteInt32LittleEndian(payload, key);
            BinaryPrimitives.WriteInt32LittleEndian(payload[4..], action);
            BinaryPrimitives.WriteSingleLittleEndian(payload[8..],
                (float)(BinaryPrimitives.ReadUInt64LittleEndian(source[24..]) / 1_000_000.0));
            if (!sink(18, payload[..12])) return false;
        }
        // Focus/capture cancellation releases held keys in the state snapshot,
        // even when there was no physical KeyUp event (or the ring overflowed).
        for (int physical = 0; physical < 256; ++physical)
        {
            ulong word = BinaryPrimitives.ReadUInt64LittleEndian(frame[(88 + physical / 64 * 8)..]);
            if ((word & (1UL << (physical % 64))) == 0) continue;
            int key = LegacyKey(physical);
            if ((released[key / 64] & (1UL << (key % 64))) != 0) continue;
            released[key / 64] |= 1UL << (key % 64);
            BinaryPrimitives.WriteInt32LittleEndian(payload, key);
            BinaryPrimitives.WriteInt32LittleEndian(payload[4..], 1);
            BinaryPrimitives.WriteSingleLittleEndian(payload[8..],
                (float)(BinaryPrimitives.ReadUInt64LittleEndian(frame[16..]) / 1_000_000.0));
            if (!sink(18, payload[..12])) return false;
        }
        return true;
    }

    private static void ValidateBatch(ReadOnlySpan<byte> frame, ReadOnlySpan<byte> events, uint count, LegacyInputSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        if (frame.Length < FrameBytes || BinaryPrimitives.ReadUInt32LittleEndian(frame) != FrameBytes ||
            BinaryPrimitives.ReadUInt32LittleEndian(frame[4..]) != 1 || count > EventCapacity ||
            events.Length < count * EventBytes)
            throw new ArgumentException("Invalid native viewport input batch.");
    }

    private static int LegacyKey(int key) => key switch
    {
        0xA0 or 0xA1 => 0x10,
        0xA2 or 0xA3 => 0x11,
        0xA4 or 0xA5 => 0x12,
        _ => key
    };
    [DllImport("BladeEngine.Runtime.dll", EntryPoint = "BladeInput_Create", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint Create();
    [DllImport("BladeEngine.Runtime.dll", EntryPoint = "BladeInput_AttachWindow", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Attach(nint input, nint window);
    [DllImport("BladeEngine.Runtime.dll", EntryPoint = "BladeInput_Destroy", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Destroy(nint input);
    [DllImport("BladeEngine.Runtime.dll", EntryPoint = "BladeInput_ReadFrame", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ReadFrame(nint input, ref byte frame, uint frameBytes, ref byte events, uint capacity, out uint count);
    [DllImport("BladeEngine.Runtime.dll", EntryPoint = "BladeInput_GetLastError", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint GetLastError();
}
