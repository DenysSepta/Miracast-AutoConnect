using Microsoft.Win32;

namespace MiracastAutoConnect.Services;

// Dedicated per-user entry. The legacy listener and its scheduled task are independent.
internal static class LoginStartup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private static string Entry => "DenysSepta.MiracastAutoConnect" + DesktopProfile.Current.Suffix;

    public static string? PreferredProfile()
    {
        if (Environment.ProcessPath is not { } exe) return null;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            if (key == null) return null;
            var entries = key.GetValueNames()
                .Where(n => n.Equals("DenysSepta.MiracastAutoConnect", StringComparison.OrdinalIgnoreCase) ||
                    n.StartsWith("DenysSepta.MiracastAutoConnect.Profile.", StringComparison.OrdinalIgnoreCase))
                .Select(n => KeyValuePair.Create(n, key.GetValue(n) as string ?? ""));
            return DesktopProfile.MatchSignInProfile(exe, entries, DesktopProfile.HasSettings);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            return null;
        }
    }

    public static bool Enabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(Entry) is string command && !string.IsNullOrWhiteSpace(command);
    }

    public static void Set(bool enabled)
    {
        if (!enabled && !Enabled()) return;
        using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
        if (!enabled)
        {
            key.DeleteValue(Entry, throwOnMissingValue: false);
            return;
        }

        string path = Environment.ProcessPath ?? throw new InvalidOperationException("The application path is unavailable.");
        if (!Path.GetFileName(path).Equals("MiracastAutoConnect.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Launch MiracastAutoConnect.exe to enable startup.");
        key.SetValue(Entry, $"\"{path}\"{DesktopProfile.Current.Arguments} --background", RegistryValueKind.String);
    }
}
