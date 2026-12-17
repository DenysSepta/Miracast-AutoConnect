using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace MiracastAutoConnect.Presentation;

internal enum StatusKind
{
    Info,
    Busy,
    Success,
    Warning,
    Error
}

// Presentation only: an explicit set of current affirmative or negative
// status phrases. Unrecognized or future messages are neutral, not “success”.
public sealed class StatusPresentation : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var message = (value as string)?.Trim();
        if (string.IsNullOrEmpty(message)) return "Hidden";

        var state = Classify(message);
        return state.ToString();
    }

    internal static StatusKind Classify(string value)
    {
        // Listener diagnostics optionally begin with a timestamp.
        if (value.Length > 20 && value[0] == '[' && value.IndexOf(']') is int bracket && bracket > 15)
            value = value[(bracket + 1)..].TrimStart();

        if (Starts(value, "Could not ", "Error:", "Failed ", "Connection failed", "ADB discovery failed",
                "Display discovery failed", "Network enumeration failed", "APK installation/replacement failed",
                "Preferences could not be saved",
                "Listener not started", "Remote capture did not complete", "ADB disconnected", "TV connection lost", "TV disconnected", "Unable to ", "Invalid "))
            return StatusKind.Error;
        if (value.Contains("IMPORTANT: enable", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("but automatic configuration", StringComparison.OrdinalIgnoreCase) ||
            Starts(value, "No Android TV", "No wireless display", "No verified Miracast", "No Android KeyEvent",
                "No key was", "Detected different buttons", "No button", "No response", "No matching ", "No exact ", "No results",
                "Install the TV companion", "Permission missing", "Not captured", "Waiting for authorization", "Device awaiting authorization",
                "Enable the ", "The TV companion’s Accessibility service is off", "Google Play", "IMPORTANT:", "Timeout", "Timed out", "The TV did not ",
                "More than one ", "Another ", "Confirm ", "Enter a valid ", "Enter the TV address", "Enter the pairing address",
                "Choose a free UDP", "Choose a PC adapter", "Choose the installed", "Choose your TV", "Rename one of", "Check the TV ", "Unsupported "))
            return StatusKind.Warning;
        if (Starts(value, "Checking ", "Looking ", "Starting ", "Pairing ", "Connecting ", "Sending ", "Working…", "Building ",
                "Opening ", "Installing ", "Validating ", "Reading ", "Backing up ", "Removing ",
                "Listening for Android KeyEvents", "Preparing remote capture", "Ready. Press the remote button",
                "Press the remote button", "Detected KEYCODE_", "Finishing remote capture", "Waiting ", "ADB discovery running"))
            return StatusKind.Busy;
        if (Starts(value, "Connected to ", "Found 1 Android TV", "Found 1 verified Miracast") ||
            Starts(value, "Settings saved", "Saved ", "Removed Android key ", "Selected ", "Captured Android ",
                "Captured key ", "APK installed/updated", "TV confirmed settings saved ",
                "Accessibility is enabled", "Listener active for ", "Listening on UDP ", "Projection request/session succeeded",
                "Miracast session detected", "Opened Accessibility settings", "Launch request sent",
                "Loaded ", "Windows Miracast listener stopped"))
            return StatusKind.Success;
        return StatusKind.Info;
    }

    private static bool Starts(string value, params string[] prefixes) =>
        Array.Exists(prefixes, prefix => value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        DependencyProperty.UnsetValue;
}

// A two-pane device workspace only when both columns have usable space.
public sealed class WorkspaceFitsColumns : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is double width && width >= 735;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        DependencyProperty.UnsetValue;
}
