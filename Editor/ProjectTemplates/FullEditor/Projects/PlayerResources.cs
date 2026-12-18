using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using BladeEngine.Packaging;

namespace BladeEditor.Projects;

// Modify only the freshly copied apphost. Keep its manifest and the project executable intact.
internal static class PlayerResources
{
    private const int Icon = 3, GroupIcon = 14, VersionInfo = 16;

    internal static void Write(string path, PlayerMetadata info, byte[]? icon)
    {
        nint update = BeginUpdateResourceW(path, false);
        if (update == 0) throw new Win32Exception();
        try
        {
            Set(VersionInfo, 1, VersionResource(info, Path.GetFileName(path)));
            if (icon != null)
            {
                // ICONDIR entries contain byte offsets. GRPICONDIR entries refer to separate RT_ICON ids.
                int count = BinaryPrimitives.ReadUInt16LittleEndian(icon.AsSpan(4));
                var group = new byte[6 + count * 14];
                icon.AsSpan(0, 6).CopyTo(group);
                for (int i = 0; i < count; ++i)
                {
                    var entry = icon.AsSpan(6 + 16 * i, 16);
                    var target = group.AsSpan(6 + 14 * i, 14);
                    entry[..12].CopyTo(target);
                    BinaryPrimitives.WriteUInt16LittleEndian(target[12..], (ushort)(i + 1));
                    int length = BinaryPrimitives.ReadInt32LittleEndian(entry[8..]);
                    int offset = BinaryPrimitives.ReadInt32LittleEndian(entry[12..]);
                    Set(Icon, i + 1, icon.AsSpan(offset, length).ToArray());
                }
                Set(GroupIcon, 1, group);
            }
        }
        catch
        {
            EndUpdateResourceW(update, true);
            throw;
        }
        if (!EndUpdateResourceW(update, false)) throw new Win32Exception();

        void Set(int type, int id, byte[] bytes)
        {
            if (!UpdateResourceW(update, type, id, 0, bytes, (uint)bytes.Length)) throw new Win32Exception();
        }
    }

    internal static void ValidateIcon(ReadOnlySpan<byte> bytes)
    {
        const string error = "Invalid Windows icon. Choose a valid .ico file.";
        if (bytes.Length < 6 || BinaryPrimitives.ReadUInt32LittleEndian(bytes) != 0x10000)
            throw new InvalidDataException(error);
        int count = BinaryPrimitives.ReadUInt16LittleEndian(bytes[4..]);
        int header = 6 + count * 16;
        if (count is 0 or > 256 || bytes.Length < header) throw new InvalidDataException(error);
        int remaining = PlayerMetadata.MaxImageBytes;
        for (int i = 0; i < count; ++i)
        {
            var entry = bytes.Slice(6 + i * 16, 16);
            int length = BinaryPrimitives.ReadInt32LittleEndian(entry[8..]);
            int offset = BinaryPrimitives.ReadInt32LittleEndian(entry[12..]);
            if (length <= 0 || length > remaining || offset < header || offset > bytes.Length - length)
                throw new InvalidDataException(error);
            remaining -= length;
        }
    }

    private static byte[] VersionResource(PlayerMetadata info, string filename)
    {
        var parts = info.Version.Split('.').Select(ushort.Parse).ToArray();
        uint high = (uint)parts[0] << 16 | parts[1];
        uint low = (uint)parts.ElementAtOrDefault(2) << 16 | parts.ElementAtOrDefault(3);
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data, Encoding.Unicode);
        Block("VS_VERSION_INFO", 52, false, () =>
        {
            // VS_FIXEDFILEINFO, followed by Unicode strings and their language/codepage pair.
            foreach (uint value in new uint[] { 0xfeef04bd, 0x10000, high, low, high, low, 0x3f, 0, 0x40004, 1, 0, 0, 0 })
                writer.Write(value);
            Block("StringFileInfo", 0, true, () => Block("040904B0", 0, true, () =>
            {
                Field("CompanyName", info.CompanyName);
                Field("FileDescription", info.ProductName);
                Field("FileVersion", info.Version);
                Field("InternalName", Path.GetFileNameWithoutExtension(filename));
                Field("OriginalFilename", filename);
                Field("ProductName", info.ProductName);
                Field("ProductVersion", info.Version);
            }));
            Block("VarFileInfo", 0, true, () => Block("Translation", 4, false, () => writer.Write(0x04b00409)));
        });
        return data.ToArray();

        void Field(string key, string value) =>
            Block(key, value.Length + 1, true, () => writer.Write(Encoding.Unicode.GetBytes(value + '\0')));

        void Align() { while (data.Position % 4 != 0) writer.Write((byte)0); }
        void Block(string key, int length, bool text, Action contents)
        {
            Align();
            long start = data.Position;
            writer.Write((ushort)0);
            writer.Write(checked((ushort)length));
            writer.Write((ushort)(text ? 1 : 0));
            writer.Write(Encoding.Unicode.GetBytes(key + '\0'));
            Align();
            contents();
            long end = data.Position;
            data.Position = start;
            writer.Write(checked((ushort)(end - start)));
            data.Position = end;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint BeginUpdateResourceW(string path, bool deleteExistingResources);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool UpdateResourceW(nint update, nint type, nint name, ushort language, byte[] data, uint size);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool EndUpdateResourceW(nint update, bool discard);
}
