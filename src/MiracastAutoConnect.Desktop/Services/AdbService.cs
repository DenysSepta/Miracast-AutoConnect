using System.Text.RegularExpressions;

namespace MiracastAutoConnect.Services;

public sealed record AdbDevice(string Serial, string State, string Details);
public sealed record AdbMdnsService(string Instance, string Service, string Endpoint, int Port);

public sealed class AdbService
{
    private readonly ProcessRunner _runner;
    public AdbService(ProcessRunner runner) => _runner = runner;

    public async Task<ProcessResult> StartServerAsync(string adbPath, CancellationToken ct = default) =>
        await _runner.RunAsync(adbPath, ["start-server"], TimeSpan.FromSeconds(15), ct);

    public async Task<IReadOnlyList<AdbDevice>> GetDevicesAsync(string adbPath, CancellationToken ct = default)
    {
        var result = await _runner.RunAsync(adbPath, ["devices", "-l"], TimeSpan.FromSeconds(15), ct);
        if (!result.Success) throw new InvalidOperationException(FormatFailure("adb devices failed", result));

        var devices = new List<AdbDevice>();
        foreach (var line in result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1))
        {
            var trimmed = line.Trim();
            if (string.IsNullOrWhiteSpace(trimmed)) continue;
            var parts = Regex.Split(trimmed, @"\s+");
            if (parts.Length >= 2)
                devices.Add(new AdbDevice(parts[0], parts[1], parts.Length > 2 ? string.Join(" ", parts.Skip(2)) : ""));
        }
        return devices;
    }

    public async Task<IReadOnlyList<AdbMdnsService>> GetMdnsServicesAsync(string adbPath, CancellationToken ct = default)
    {
        var result = await _runner.RunAsync(adbPath, ["mdns", "services"], TimeSpan.FromSeconds(15), ct);
        if (!result.Success) throw new InvalidOperationException(FormatFailure("ADB mDNS discovery failed", result));

        var services = new List<AdbMdnsService>();
        foreach (var line in result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var match = Regex.Match(line.Trim(), @"^(?<instance>\S+)\s+(?<service>_adb(?:-tls-(?:pairing|connect))?\._tcp\.?)\s+(?<endpoint>\[[^\]]+\]|\S+):(?<port>\d+)$");
            if (match.Success && int.TryParse(match.Groups["port"].Value, out var port) && port is >= 1 and <= 65535)
                services.Add(new AdbMdnsService(match.Groups["instance"].Value, match.Groups["service"].Value, match.Groups["endpoint"].Value, port));
        }
        return services;
    }

    public async Task<ProcessResult> PairAsync(string adbPath, string endpoint, string pairingCode, CancellationToken ct = default)
    {
        if (!IsValidEndpoint(endpoint))
            throw new ArgumentException("Invalid ADB pairing endpoint. Use a valid host/IP and port from 1 to 65535.", nameof(endpoint));
        if (!Regex.IsMatch(pairingCode, @"^\d{6}$"))
            throw new ArgumentException("The Android TV pairing code must contain six digits.", nameof(pairingCode));
        return await _runner.RunAsync(adbPath, ["pair", endpoint, pairingCode], TimeSpan.FromSeconds(30), ct);
    }

    public async Task<ProcessResult> ConnectAsync(string adbPath, string endpoint, CancellationToken ct = default)
    {
        if (!IsValidEndpoint(endpoint))
            throw new ArgumentException("Invalid ADB connection endpoint. Use a valid host/IP and port from 1 to 65535.", nameof(endpoint));
        return await _runner.RunAsync(adbPath, ["connect", endpoint], TimeSpan.FromSeconds(20), ct);
    }

    // Older Android TVs can disappear from "adb devices" on reboot and never
    // advertise a connect service over mDNS. Only retry saved network endpoints.
    internal async Task<IReadOnlyList<AdbDevice>> RestoreSavedAsync(string adbPath,
        IEnumerable<string> serials, IReadOnlyList<AdbDevice> devices, CancellationToken ct = default)
    {
        var missing = serials.Where(IsValidEndpoint)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(s => !devices.Any(d => d.State != "offline" &&
                d.Serial.Equals(s, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (missing.Length == 0) return devices;
        using var limit = new SemaphoreSlim(3);
        await Task.WhenAll(missing.Select(async endpoint =>
        {
            await limit.WaitAsync(ct);
            try { await _runner.RunAsync(adbPath, ["connect", endpoint], TimeSpan.FromSeconds(5), ct); }
            finally { limit.Release(); }
        }));
        // adb connect can exit successfully even when the connection failed.
        return await GetDevicesAsync(adbPath, ct);
    }

    private static bool IsValidEndpoint(string endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) return false;
        var separator = endpoint.LastIndexOf(':');
        if (separator <= 0 ||
            !int.TryParse(endpoint[(separator + 1)..], out var port) ||
            port is < 1 or > 65535)
            return false;

        var host = endpoint[..separator];
        if (host.StartsWith("[", StringComparison.Ordinal) &&
            host.EndsWith("]", StringComparison.Ordinal))
            host = host[1..^1];

        if (System.Net.IPAddress.TryParse(host, out _))
            return true;

        return Regex.IsMatch(host, @"^[A-Za-z0-9](?:[A-Za-z0-9.-]*[A-Za-z0-9])?$");
    }

    public async Task<ProcessResult> ShellAsync(string adbPath, string serial, string command, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(serial)) throw new ArgumentException("An ADB device serial is required.", nameof(serial));
        return await _runner.RunAsync(adbPath, ["-s", serial, "shell", command], TimeSpan.FromSeconds(15), ct);
    }

    private static string FormatFailure(string title, ProcessResult result) =>
        $"{title}. Exit code: {result.ExitCode}. {result.StandardError}".Trim();
}
