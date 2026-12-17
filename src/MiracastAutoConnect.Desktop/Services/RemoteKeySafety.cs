using System.Globalization;
using System.Text.RegularExpressions;

namespace MiracastAutoConnect.Services;

internal sealed record RemoteKeyObservation(bool CaptureMarkerFound, int? Code, string? KeyName,
    string? LaunchedPackage, bool OpenedPlayStore, string? PlayStoreTarget, bool DifferentKeys = false);

internal static class RemoteKeySafety
{
    internal const string CompanionPackage = "io.github.denyssepta.miracastautoconnect";
    internal const string LegacyCompanionPackage = "com.example.miracast_opener";
    internal const string PlayStorePackage = "com.android.vending";
    private const string PackagePattern = @"[A-Za-z0-9_]+(?:\.[A-Za-z0-9_]+)+";

    // Unknown apps retain their verified package ID rather than a guessed name.
    internal static string DisplayApp(string package) => package.ToLowerInvariant() switch
    {
        "com.netflix.ninja" or "com.netflix.mediaclient" => $"Netflix ({package})",
        "com.android.vending" => $"Google Play Store ({package})",
        "com.google.android.youtube.tv" => $"YouTube ({package})",
        "com.amazon.amazonvideo.livingroom" => $"Prime Video ({package})",
        "com.disney.disneyplus" => $"Disney+ ({package})",
        _ => package
    };

    internal static readonly string[] KnownMiracastReceiverPackages =
    [
        "com.xiaomi.mitv.smartshare",
        "com.samsung.android.smartmirroring",
        "com.mediatek.ww.wifidisplay",
        "com.mstar.android.miracast",
        "com.realtek.miracast",
        "com.actions.wifidisplay",
        "com.eostek.tv.player",
        "com.cvte.tv.miracast"
    ];

    private static readonly HashSet<string> ProtectedPackages = new(StringComparer.OrdinalIgnoreCase)
    {

            "com.android.systemui",
            "com.android.settings",
            "com.android.tv.settings",
            "com.android.tvlauncher",
            "com.google.android.tvlauncher",
            "com.google.android.tvrecommendations",
            "com.google.android.apps.tv.launcherx",
            "com.google.android.gms",
            "com.google.android.gsf",
            "com.android.permissioncontroller",
            "com.google.android.permissioncontroller",
            "com.android.packageinstaller",
            "com.android.vending",
            "com.android.bluetooth",
            "com.android.networkstack",
            "com.android.inputmethod.latin",
            "com.google.android.inputmethod.latin",
            "com.android.providers.tv",
            "com.android.providers.settings",
            "com.android.providers.media",
            "com.android.providers.contacts"
,
        "android",
        CompanionPackage,
        LegacyCompanionPackage
    };

    internal static bool IsProtectedPackage(string? package, params string?[] receivers) =>
        string.IsNullOrWhiteSpace(package) || !Regex.IsMatch(package, $"^{PackagePattern}$") ||
        ProtectedPackages.Contains(package) ||
        package.StartsWith("com.android.providers.", StringComparison.OrdinalIgnoreCase) ||
        KnownMiracastReceiverPackages.Contains(package, StringComparer.OrdinalIgnoreCase) ||
        receivers.Any(receiver => string.Equals(receiver, package, StringComparison.OrdinalIgnoreCase));

    internal static bool IsEligibleUserApp(TvPackage? target, params string?[] receivers) =>
        target is { IsEnabled: true, IsSystemApp: false } && !IsProtectedPackage(target.PackageName, receivers);

    internal static bool IsDevAccessibilityEnabled(AccessibilityState state) =>
        state.Enabled && state.EnabledServicesRaw.Split(':').Any(component =>
            component == CompanionPackage + "/.RemoteButtonService" ||
            component == CompanionPackage + "/" + CompanionPackage + ".RemoteButtonService");

    internal static bool IsAdbDisconnected(string message) => Regex.IsMatch(message,
        @"\bdevice(?:\s+'[^']+')?\s+(?:offline|not found|unauthorized)\b|\bno devices/emulators found\b|\btransport (?:error|closed)\b|\bconnection reset\b",
        RegexOptions.IgnoreCase);

    private static bool IsMarker(string line, string marker) => Regex.IsMatch(line,
        $@"^I/MiracastAutoConnect\s*\(\s*\d+\):\s*{Regex.Escape(marker)}$");

    private static (int Code, string Name)? ReadDown(string line)
    {
        var key = Regex.Match(line,
            @"^I/MiracastAutoConnect\s*\(\s*\d+\):\s*REMOTE_KEY keyCode=(?<code>\d+) keyName=(?<name>[A-Za-z0-9_]+) action=0(?:\s+repeat=0)?\s*$");
        return key.Success && int.TryParse(key.Groups["code"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var code) &&
            code is >= 0 and <= 65535 ? (code, key.Groups["name"].Value) : null;
    }

    // Let the user stop pressing as soon as the first DOWN arrives. Only the
    // complete capture can decide whether a binding or app is unambiguous.
    internal static Action<string> PreviewFirstKey(string marker, IProgress<string> progress)
    {
        bool ready = false;
        return line =>
        {
            if (!ready) ready = IsMarker(line, marker);
            else if (ReadDown(line) is { } key)
            {
                ready = false;
                progress.Report(key.Name);
            }
        };
    }

    internal static RemoteKeyObservation Observe(string log, string marker)
    {
        var lines = log.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
        var markerIndex = Array.FindLastIndex(lines, line => IsMarker(line, marker));
        if (markerIndex < 0) return new(false, null, null, null, false, null);

        int? code = null;
        string? keyName = null;
        var pressCount = 0;
        var differentKeys = false;
        var postKeyPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var marketTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var openedPlayStore = false;
        foreach (var line in lines.Skip(markerIndex + 1))
        {
            if (ReadDown(line) is { } key)
            {
                pressCount++;
                if (code is not null && code != key.Code) differentKeys = true;
                code = key.Code;
                keyName = key.Name;
                continue;
            }

            var start = Regex.Match(line,
                $@"^I/(?:ActivityTaskManager|ActivityManager)\s*\(\s*\d+\):\s*START\s+u0\b.*?\bcmp=(?<package>{PackagePattern})/");
            if (!start.Success) continue; // Displayed/foreground does not prove a launch.
            var target = start.Groups["package"].Value;
            if (string.Equals(target, PlayStorePackage, StringComparison.OrdinalIgnoreCase))
            {
                openedPlayStore = true;
                var market = Regex.Match(line, $@"\bdat=market://details\?id=(?<package>{PackagePattern})(?=[\s&}}]|$)");
                if (market.Success) marketTargets.Add(market.Groups["package"].Value);
            }
            if (code is not null) postKeyPackages.Add(target);
        }

        return new(true, differentKeys ? null : code, differentKeys ? null : keyName,
            pressCount == 1 && !openedPlayStore && postKeyPackages.Count == 1 ? postKeyPackages.Single() : null,
            openedPlayStore, marketTargets.Count == 1 ? marketTargets.Single() : null, differentKeys);
    }
}
