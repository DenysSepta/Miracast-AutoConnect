using System.IO;
using System.Security.Cryptography;

namespace MiracastAutoConnect.Services;

internal static class TriggerKey
{
    internal static string For(string profileId) => Load(DesktopProfile.Current.DirectoryPath, Guid.Parse(profileId));

    internal static string Load(string directory, Guid id)
    {
        var path = Path.Combine(directory, $"pairing-{id:N}.bin");
        Directory.CreateDirectory(directory);
        if (!File.Exists(path))
        {
            var temp = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                var encrypted = ProtectedData.Protect(RandomNumberGenerator.GetBytes(32),
                    id.ToByteArray(), DataProtectionScope.CurrentUser);
                File.WriteAllBytes(temp, encrypted);
                try { File.Move(temp, path); }
                catch (IOException) when (File.Exists(path)) { } // Another caller won.
            }
            finally { File.Delete(temp); }
        }
        var key = ProtectedData.Unprotect(File.ReadAllBytes(path), id.ToByteArray(), DataProtectionScope.CurrentUser);
        if (key.Length != 32) throw new CryptographicException("Invalid AutoConnect pairing key.");
        return Convert.ToHexString(key).ToLowerInvariant();
    }
}
