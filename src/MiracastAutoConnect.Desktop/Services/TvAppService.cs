using System.Text.RegularExpressions;

namespace MiracastAutoConnect.Services;

public sealed record TvPackage(string PackageName, bool IsSystemApp, bool IsEnabled = true);
public sealed record AccessibilityState(bool Enabled, string EnabledServicesRaw);

/// <summary>
/// Android TV package inspection, companion setup, and explicitly confirmed package actions.
/// Companion updates are attempted with adb install -r before any separately confirmed replacement.
/// </summary>
public sealed class TvAppService
{
    private const string CompanionReceiver = "io.github.denyssepta.miracastautoconnect/.CompanionConfigReceiver";
    private const int ConfigAck = 43;
    private const int CaptureAck = 42;

    private readonly AdbService _adb;
    private readonly ProcessRunner _runner;

    public TvAppService(AdbService adb, ProcessRunner runner)
    {
        _adb = adb;
        _runner = runner;
    }

    public async Task<IReadOnlyList<TvPackage>> GetInstalledPackagesAsync(
        string adbPath, string serial, CancellationToken ct = default)
    {
        var result = await _adb.ShellAsync(adbPath, serial, "pm list packages -f", ct);
        if (!result.Success)
            throw new InvalidOperationException($"Could not list TV packages: {result.StandardError}");

        // File paths alone are not a reliable system-app test: Android may place
        // updates to preinstalled OEM apps under /data/app. Ask PackageManager
        // for its system-package set and use the path only as a fallback.
        var systemResult = await _adb.ShellAsync(adbPath, serial, "pm list packages -s", ct);
        if (!systemResult.Success)
            throw new InvalidOperationException($"Could not classify system TV packages: {systemResult.StandardError}");

        var systemPackages = systemResult.StandardOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => Regex.Match(line.Trim(), @"^package:(?<name>[A-Za-z0-9_.]+)$"))
            .Where(match => match.Success)
            .Select(match => match.Groups["name"].Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var disabledResult = await _adb.ShellAsync(adbPath, serial, "pm list packages -d", ct);
        if (!disabledResult.Success)
            throw new InvalidOperationException($"Could not inspect disabled TV packages: {disabledResult.StandardError}");
        var disabledPackages = disabledResult.StandardOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => Regex.Match(line.Trim(), @"^package:(?<name>[A-Za-z0-9_.]+)$"))
            .Where(match => match.Success)
            .Select(match => match.Groups["name"].Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var packages = new List<TvPackage>();
        foreach (var line in result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var match = Regex.Match(line.Trim(), @"^package:(?:.+?=)?(?<name>[A-Za-z0-9_.]+)$");
            if (match.Success)
            {
                var packageName = match.Groups["name"].Value;
                var isSystem = systemPackages.Contains(packageName) ||
                               line.Contains("/system/", StringComparison.OrdinalIgnoreCase) ||
                               line.Contains("/product/", StringComparison.OrdinalIgnoreCase) ||
                               line.Contains("/system_ext/", StringComparison.OrdinalIgnoreCase) ||
                               line.Contains("/vendor/", StringComparison.OrdinalIgnoreCase);
                packages.Add(new TvPackage(packageName, isSystem, !disabledPackages.Contains(packageName)));
            }
        }
        return packages.OrderBy(p => p.PackageName, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal async Task<HashSet<string>> GetLauncherPackagesAsync(string adbPath, string serial)
    {
        var packages = new HashSet<string>(StringComparer.Ordinal);
        foreach (var category in new[] { "LAUNCHER", "LEANBACK_LAUNCHER" })
        {
            var result = await _adb.ShellAsync(adbPath, serial,
                $"cmd package query-activities --components -a android.intent.action.MAIN -c android.intent.category.{category}");
            // Older TVs may lack the query command. Keep the installed-app fallback.
            if (!result.Success || result.StandardOutput.Contains("Unknown", StringComparison.OrdinalIgnoreCase))
                return [];
            foreach (Match match in Regex.Matches(result.StandardOutput,
                         @"(?m)^\s*(?<app>[A-Za-z0-9_]+(?:\.[A-Za-z0-9_]+)+)/\S+"))
                packages.Add(match.Groups["app"].Value);
        }
        return packages;
    }

    public async Task<bool> IsAndroidTvAsync(
        string adbPath, string serial, CancellationToken ct = default)
    {
        var result = await _adb.ShellAsync(adbPath, serial, "pm list features", ct);
        if (!result.Success)
            throw new InvalidOperationException($"Could not inspect Android TV features: {result.StandardError}");
        return result.StandardOutput.Contains("android.software.leanback", StringComparison.OrdinalIgnoreCase) ||
               result.StandardOutput.Contains("android.hardware.type.television", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<string> FindLeanbackLaunchersAsync(
        string adbPath, string serial, CancellationToken ct = default)
    {
        var result = await _adb.ShellAsync(
            adbPath, serial,
            "cmd package query-activities -a android.intent.action.MAIN -c android.intent.category.LEANBACK_LAUNCHER",
            ct);
        if (!result.Success)
            throw new InvalidOperationException($"Could not query Android TV launcher apps: {result.StandardError}");
        return result.StandardOutput;
    }

    public async Task<AccessibilityState> GetAccessibilityStateAsync(
        string adbPath, string serial, CancellationToken ct = default)
    {
        var enabled = await _adb.ShellAsync(adbPath, serial, "settings get secure accessibility_enabled", ct);
        var services = await _adb.ShellAsync(adbPath, serial, "settings get secure enabled_accessibility_services", ct);
        if (!enabled.Success || !services.Success)
            throw new InvalidOperationException("Could not read Android Accessibility settings. Check that ADB debugging is authorized.");
        return new AccessibilityState(
            enabled.StandardOutput.Trim() == "1",
            services.StandardOutput.Trim());
    }

    public async Task<string> CaptureRemoteInputEventsAsync(
        string adbPath, string serial, TimeSpan captureDuration, CancellationToken ct = default)
    {
        if (captureDuration < TimeSpan.FromSeconds(2) || captureDuration > TimeSpan.FromSeconds(30))
            throw new ArgumentOutOfRangeException(nameof(captureDuration), "Capture duration must be between 2 and 30 seconds.");

        var result = await _runner.RunAsync(
            adbPath,
            ["-s", serial, "shell", "getevent", "-lt"],
            captureDuration,
            ct);

        if (string.IsNullOrWhiteSpace(result.StandardOutput) && !string.IsNullOrWhiteSpace(result.StandardError))
            throw new InvalidOperationException(
                $"This TV does not expose input events through ADB (getevent). The device may require elevated privileges. Details: {result.StandardError}");

        return result.StandardOutput;
    }


    public async Task<ProcessResult> SetRemoteKeyCaptureModeAsync(
        string adbPath, string serial, bool enabled, CancellationToken ct = default)
    {
        var result = await _runner.RunAsync(
            adbPath,
            ["-s", serial, "shell", "am", "broadcast",
             "--include-stopped-packages",
             "-n", CompanionReceiver,
             "-a", "io.github.denyssepta.miracastautoconnect.CAPTURE_KEY",
             "--ez", "enabled", enabled ? "true" : "false"],
            TimeSpan.FromSeconds(15), ct);
        return RequireCompanionAck(result, CaptureAck);
    }

    public async Task<string> MarkRemoteKeyCaptureAsync(string adbPath, string serial, CancellationToken ct = default)
    {
        // Scope logcat to this capture only, without clearing the TV's log buffer.
        var marker = "MIRACAST_CAPTURE_" + Guid.NewGuid().ToString("N");
        var result = await _runner.RunAsync(adbPath,
            ["-s", serial, "shell", "log", "-p", "i", "-t", "MiracastAutoConnect", marker],
            TimeSpan.FromSeconds(10), ct);
        if (!result.Success)
            throw new InvalidOperationException($"Could not mark the remote capture window: {result.StandardError} {result.StandardOutput}".Trim());
        return marker;
    }

    public async Task<string> CaptureAndroidRemoteKeyAsync(
        string adbPath, string serial, TimeSpan captureDuration, CancellationToken ct = default,
        Action<string>? onOutputLine = null)
    {
        if (captureDuration < TimeSpan.FromSeconds(2) || captureDuration > TimeSpan.FromSeconds(30))
            throw new ArgumentOutOfRangeException(nameof(captureDuration), "Capture duration must be between 2 and 30 seconds.");

        var result = await _runner.RunAsync(
            adbPath,
            ["-s", serial, "logcat", "-T", "512", "-v", "brief", "-s",
             "MiracastAutoConnect:I", "ActivityTaskManager:I", "ActivityManager:I"],
            captureDuration,
            ct, onOutputLine: onOutputLine);

        // A timeout ends the live logcat stream normally, unless ADB indicated a transport failure.
        if (RemoteKeySafety.IsAdbDisconnected(result.StandardError) || (!result.TimedOut && !result.Success))
            throw new InvalidOperationException(
                $"Could not capture Android remote-key events. {result.StandardError} {result.StandardOutput}".Trim());

        return result.StandardOutput;
    }

    public async Task<ProcessResult> SetPackageEnabledAsync(
        string adbPath, string serial, string packageName, bool enabled, CancellationToken ct = default)
    {
        if (!Regex.IsMatch(packageName, @"^[A-Za-z0-9_]+(?:\.[A-Za-z0-9_]+)+$"))
            throw new ArgumentException("Invalid Android package name.", nameof(packageName));

        if (!enabled)
            throw new InvalidOperationException("Use the explicitly confirmed, verified key-app disable path.");

        return await _runner.RunAsync(adbPath, ["-s", serial, "shell", "pm", "enable", packageName],
            TimeSpan.FromSeconds(20), ct);
    }

    public async Task<ProcessResult> DisableVerifiedKeyAppAsync(
        string adbPath, string serial, string packageName, string? savedReceiver, string? selectedReceiver,
        CancellationToken ct = default)
    {
        if (RemoteKeySafety.IsProtectedPackage(packageName, savedReceiver, selectedReceiver))
            throw new InvalidOperationException("Refusing to disable a protected TV package.");

        var target = (await GetInstalledPackagesAsync(adbPath, serial, ct)).FirstOrDefault(candidate =>
            candidate.PackageName.Equals(packageName, StringComparison.OrdinalIgnoreCase));
        if (!RemoteKeySafety.IsEligibleUserApp(target, savedReceiver, selectedReceiver))
            throw new InvalidOperationException("The selected package was not confirmed as an enabled, unprotected user-installed app.");

        return await _runner.RunAsync(adbPath, ["-s", serial, "shell", "pm", "disable-user", "--user", "0", packageName],
            TimeSpan.FromSeconds(20), ct);
    }

    public async Task<ProcessResult> LaunchPackageAsync(
        string adbPath, string serial, string packageName, CancellationToken ct = default)
    {
        if (!Regex.IsMatch(packageName, @"^[A-Za-z0-9_]+(?:\.[A-Za-z0-9_]+)+$"))
            throw new ArgumentException("Invalid Android package name.", nameof(packageName));

        // monkey asks PackageManager to launch the app's exported launcher activity.
        return await _runner.RunAsync(
            adbPath, ["-s", serial, "shell", "monkey", "-p", packageName, "1"],
            TimeSpan.FromSeconds(20), ct);
    }

    public async Task<ProcessResult> InstallOrUpdateApkAsync(
        string adbPath, string serial, string apkPath, CancellationToken ct = default)
    {
        if (!File.Exists(apkPath))
            throw new FileNotFoundException("APK file was not found.", apkPath);

        // -r replaces the package while retaining its data. Android rejects incompatible
        // signing certificates; we intentionally do not uninstall or clear app data.
        return await _runner.RunAsync(
            adbPath, ["-s", serial, "install", "-r", apkPath],
            TimeSpan.FromMinutes(2), ct);
    }

    public async Task<ProcessResult> UninstallPackageAsync(
        string adbPath, string serial, string packageName, CancellationToken ct = default)
    {
        if (!Regex.IsMatch(packageName, @"^[A-Za-z0-9_]+(?:\.[A-Za-z0-9_]+)+$"))
            throw new ArgumentException("Invalid Android package name.", nameof(packageName));

        return await _runner.RunAsync(
            adbPath, ["-s", serial, "uninstall", packageName],
            TimeSpan.FromSeconds(45), ct);
    }

    public async Task<IReadOnlyList<string>> PullInstalledApksAsync(
        string adbPath, string serial, string packageName, string destinationDirectory,
        CancellationToken ct = default)
    {
        if (!Regex.IsMatch(packageName, @"^[A-Za-z0-9_]+(?:\.[A-Za-z0-9_]+)+$"))
            throw new ArgumentException("Invalid Android package name.", nameof(packageName));

        var paths = await GetPackagePathAsync(adbPath, serial, packageName, ct);
        if (!paths.Success)
            throw new InvalidOperationException($"Could not locate installed APK files: {paths.StandardError}");

        var remotePaths = paths.StandardOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("package:", StringComparison.Ordinal))
            .Select(line => line["package:".Length..])
            .Where(path => path.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(path => path.EndsWith("/base.apk", StringComparison.Ordinal) ? 0 : 1)
            .ToArray();

        if (remotePaths.Length == 0 ||
            !remotePaths.Any(path => path.EndsWith("/base.apk", StringComparison.Ordinal)))
            throw new InvalidOperationException("Android did not return a complete base.apk path for this package.");

        Directory.CreateDirectory(destinationDirectory);
        var localPaths = new List<string>();
        var localFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var remotePath in remotePaths)
        {
            var fileName = Path.GetFileName(remotePath);
            if (string.IsNullOrWhiteSpace(fileName) ||
                !Regex.IsMatch(fileName, @"^[A-Za-z0-9_.-]+\.apk$", RegexOptions.IgnoreCase) ||
                !localFileNames.Add(fileName))
                throw new InvalidDataException("Android returned an unexpected APK file name; backup was stopped before uninstall.");

            var destinationPath = Path.Combine(destinationDirectory, fileName);
            var pull = await _runner.RunAsync(
                adbPath, ["-s", serial, "pull", remotePath, destinationPath],
                TimeSpan.FromSeconds(60), ct);
            if (!pull.Success || !File.Exists(destinationPath))
                throw new InvalidOperationException(
                    $"Could not back up installed APK component '{fileName}'. {pull.StandardError} {pull.StandardOutput}".Trim());
            localPaths.Add(destinationPath);
        }

        return localPaths;
    }

    public async Task<ProcessResult> InstallMultipleApksAsync(
        string adbPath, string serial, IReadOnlyList<string> apkPaths, CancellationToken ct = default)
    {
        if (apkPaths.Count == 0 || apkPaths.Any(path => !File.Exists(path)))
            throw new FileNotFoundException("One or more APK files required for rollback are missing.");

        if (apkPaths.Count == 1)
            return await InstallOrUpdateApkAsync(adbPath, serial, apkPaths[0], ct);

        return await _runner.RunAsync(
            adbPath, new[] { "-s", serial, "install-multiple", "-r" }.Concat(apkPaths),
            TimeSpan.FromMinutes(2), ct);
    }

    public async Task<ProcessResult> ConfigureCompanionAsync(
        string adbPath, string serial, string? receiverPackage, string pcIpv4, int udpPort,
        string androidKeyCodes, string triggerKey, CancellationToken ct = default, bool preserveExistingReceiver = false)
    {
        if (!string.IsNullOrWhiteSpace(receiverPackage) &&
            !Regex.IsMatch(receiverPackage, @"^[A-Za-z0-9_]+(?:\.[A-Za-z0-9_]+)+$"))
            throw new ArgumentException("Invalid Android package name.", nameof(receiverPackage));
        if (!System.Net.IPAddress.TryParse(pcIpv4, out var address) ||
            address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            throw new ArgumentException("A valid PC IPv4 address is required.", nameof(pcIpv4));
        if (udpPort is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(udpPort), "UDP port must be between 1 and 65535.");
        if (!Regex.IsMatch(androidKeyCodes, @"^\d{1,5}(,\d{1,5})*$") ||
            androidKeyCodes.Split(',').Any(value => !int.TryParse(value, out var code) || code is < 0 or > 65535))
            throw new ArgumentException("Use comma-separated Android KeyEvent key codes (0–65535). Linux getevent values are not interchangeable.", nameof(androidKeyCodes));

        if (!Regex.IsMatch(triggerKey, @"\A[0-9a-f]{64}\z"))
            throw new ArgumentException("Invalid pairing key.", nameof(triggerKey));

        // Keep the secret out of the Windows command line. Quote all variable shell
        // arguments, including an empty receiver (clear a previous selection).
        static string Quote(string value) => "'" + value.Replace("'", "'\\''") + "'";
        var command = $"am broadcast --include-stopped-packages -n {CompanionReceiver} " +
                      "-a io.github.denyssepta.miracastautoconnect.CONFIGURE_V2";
        if (!preserveExistingReceiver || !string.IsNullOrWhiteSpace(receiverPackage))
            command += " --es receiver_package " + Quote(receiverPackage ?? "");
        command += $" --es pc_ip {address} --ei udp_port {udpPort} --es trigger_key_codes {Quote(androidKeyCodes)}" +
                   $" --es trigger_secret {triggerKey}\n";
        var result = await _runner.RunAsync(adbPath, ["-s", serial, "shell", "-T"],
            TimeSpan.FromSeconds(20), ct, standardInput: command);
        result = result with { StandardOutput = result.StandardOutput.Replace(triggerKey, "[redacted]"),
                               StandardError = result.StandardError.Replace(triggerKey, "[redacted]") };
        return RequireCompanionAck(result, ConfigAck);
    }

    internal static ProcessResult RequireCompanionAck(ProcessResult result, int expected)
    {
        if ((result.StandardError + "\n" + result.StandardOutput).Contains(
            "Cannot broadcast before boot completed", StringComparison.OrdinalIgnoreCase))
            return result with { ExitCode = 4,
                StandardError = "Android is still starting. Wait until the TV home screen is ready, then retry." };
        if (!result.Success) return result;
        var completionLines = result.StandardOutput.Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("Broadcast completed:", StringComparison.Ordinal))
            .ToArray();
        if (completionLines.Length == 1 &&
            string.Equals(completionLines[0], FormattableString.Invariant($"Broadcast completed: result={expected}"), StringComparison.Ordinal))
            return result;

        var detail = "The TV companion did not confirm the command. Update both apps to 1.3 or later and use Sync to TV. If already updated, open it once from the TV’s app list, return to the TV home screen, and retry. Older builds may need an update signed with the same key.";
        return result with { ExitCode = 4, StandardError = string.IsNullOrWhiteSpace(result.StandardError)
            ? detail : result.StandardError.TrimEnd() + Environment.NewLine + detail };
    }

    public async Task<bool> IsPackageInstalledAsync(
        string adbPath, string serial, string packageName, CancellationToken ct = default)
    {
        if (!Regex.IsMatch(packageName, @"^[A-Za-z0-9_]+(?:\.[A-Za-z0-9_]+)+$"))
            throw new ArgumentException("Invalid Android package name.", nameof(packageName));

        // Unlike pm path, a successful package-list query returns 0 even if
        // the package does not exist. Keep transport errors distinct from absence.
        var result = await _runner.RunAsync(adbPath,
            ["-s", serial, "shell", "pm", "list", "packages", "--user", "0", packageName],
            TimeSpan.FromSeconds(15), ct);
        if (!result.Success || !string.IsNullOrWhiteSpace(result.StandardError))
            throw new InvalidOperationException(
                $"Could not check the companion installation on the selected TV. {result.StandardError} {result.StandardOutput}".Trim());

        var lines = result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Any(line => !line.StartsWith("package:", StringComparison.Ordinal)))
            throw new InvalidOperationException("Android returned an unexpected response when checking the companion installation.");

        // The PackageManager filter is a substring match; require an exact name.
        return lines.Any(line => line.Equals($"package:{packageName}", StringComparison.Ordinal));
    }

    public async Task<ProcessResult> GetPackagePathAsync(
        string adbPath, string serial, string packageName, CancellationToken ct = default)
    {
        if (!Regex.IsMatch(packageName, @"^[A-Za-z0-9_]+(?:\.[A-Za-z0-9_]+)+$"))
            throw new ArgumentException("Invalid Android package name.", nameof(packageName));

        return await _runner.RunAsync(
            adbPath, ["-s", serial, "shell", "pm", "path", packageName],
            TimeSpan.FromSeconds(15), ct);
    }
}
