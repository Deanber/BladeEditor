using System.Diagnostics;
using System.Security.Cryptography;
using BladeEngine.Packaging;

namespace BladeEditor.Projects;

internal static class PlayerKeys
{
    private static string Cache(string root, string id) =>
        Path.Combine(root, ".blade", "player-keys", id + ".dpapi");

    internal static string Configure(string root, string file, bool generate)
    {
        if (!file.EndsWith(".bladebuildkey", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Choose a .bladebuildkey file.");
        if (ProjectFiles.Contains(root, file) || File.Exists(Path.Combine(Path.GetDirectoryName(file)!, PlayerArchive.FileName)))
            throw new InvalidOperationException("Keep the build key outside the project and the install directory.");
        byte[] master = generate ? RandomNumberGenerator.GetBytes(PlayerArchive.KeySize) : PlayerArchive.ReadKeyFile(file);
        try
        {
            string id = Convert.ToHexString(SHA256.HashData(master));
            if (generate) SaveNew(file, master, ".bladebuildkey");
            string cache = Cache(root, id);
            Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
            byte[] encrypted = ProtectedData.Protect(master, null, DataProtectionScope.CurrentUser);
            ProjectFiles.Write(cache, stream => stream.Write(encrypted), overwrite: true);
            return id;
        }
        catch (CryptographicException error) { throw new IOException("Cannot protect the local Player key.", error); }
        finally { CryptographicOperations.ZeroMemory(master); }
    }

    private static void SaveNew(string path, byte[] key, string extension)
    {
        if (!path.EndsWith(extension, StringComparison.OrdinalIgnoreCase) || File.Exists(path))
            throw new InvalidOperationException($"Choose a new {extension} file. Existing keys are never overwritten.");
        ProjectFiles.Write(path, stream =>
        {
            using var text = new StreamWriter(stream);
            text.Write(Convert.ToBase64String(key));
        });
    }

    internal static byte[]? Unlock(string root, byte[] header)
    {
        if (PlayerArchive.KeyId(header) is not { } id) return null;
        try
        {
            byte[] master = ProtectedData.Unprotect(File.ReadAllBytes(Cache(root, id)), null, DataProtectionScope.CurrentUser);
            try
            {
                if (master.Length != PlayerArchive.KeySize || Convert.ToHexString(SHA256.HashData(master)) != id)
                    throw new CryptographicException();
                return PlayerArchive.DeriveUnlock(master, header);
            }
            finally { CryptographicOperations.ZeroMemory(master); }
        }
        catch (Exception error) when (error is CryptographicException or IOException or UnauthorizedAccessException)
        {
            throw new IOException($"Player key {id[..12]} is unavailable. Import the matching build key in Project / Player.", error);
        }
    }

    private static byte[]? PackageUnlock(string root, string package)
    {
        using var file = File.OpenRead(Path.Combine(package, PlayerArchive.FileName));
        return Unlock(root, PlayerArchive.ReadHeader(file));
    }

    internal static void Export(string root, string package, string file)
    {
        if (ProjectFiles.Contains(package, file) || ProjectFiles.Contains(root, file))
            throw new InvalidOperationException("Save the unlock key outside the project and the package.");
        byte[] unlock = PackageUnlock(root, package) ?? throw new InvalidOperationException("This build unlocks automatically.");
        try { SaveNew(file, unlock, ".bladeunlock"); }
        finally { CryptographicOperations.ZeroMemory(unlock); }
    }

    internal static void Run(string root, string executable)
    {
        string package = Path.GetDirectoryName(executable)!;
        var start = new ProcessStartInfo(executable) { WorkingDirectory = package, UseShellExecute = false };
        start.Environment.Remove(PlayerArchive.UnlockVariable);
        byte[]? unlock = PackageUnlock(root, package);
        try
        {
            if (unlock != null) start.Environment[PlayerArchive.UnlockVariable] = Convert.ToBase64String(unlock);
            Process.Start(start)?.Dispose();
        }
        finally
        {
            start.Environment.Remove(PlayerArchive.UnlockVariable);
            if (unlock != null) CryptographicOperations.ZeroMemory(unlock);
        }
    }
}
