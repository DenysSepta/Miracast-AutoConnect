using Microsoft.Win32;

namespace MiracastAutoConnect.Services;

// Dedicated per-user entry. The legacy listener and its scheduled task are independent.
internal static class LoginStartup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private static string Entry => "DenysSepta.MiracastAutoConnect" + DesktopProfile.Current.Suffix;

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
