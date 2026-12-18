using System.Diagnostics;
using System.IO;
using System.Text;

namespace MiracastAutoConnect.Services;

public sealed class ListenerExitedEventArgs : EventArgs
{
    public string ProfileId { get; }
    public int ExitCode { get; }

    public ListenerExitedEventArgs(string profileId, int exitCode)
    {
        ProfileId = profileId;
        ExitCode = exitCode;
    }
}

/// <summary>
/// Owns one Windows PowerShell 5.1 UDP listener per saved TV profile.
/// Each profile must use a distinct UDP port when running concurrently.
/// </summary>
public sealed class WindowsListenerService : IDisposable
{
    private readonly object _gate = new();
    private readonly object _logDispatch = new();
    private readonly Dictionary<string, Process> _processes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FileSystemWatcher> _watchers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _logOffsets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _processPorts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<int> _startingPorts = [];
    private readonly HashSet<string> _startingProfiles = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public event EventHandler<ListenerExitedEventArgs>? Exited;
    public event EventHandler<ListenerStatusEventArgs>? StatusChanged;

    public int RunningCount
    {
        get
        {
            lock (_gate)
                return _processes.Values.Count(IsAlive);
        }
    }

    public bool IsRunning(string profileId)
    {
        lock (_gate)
            return _processes.TryGetValue(profileId, out var process) && IsAlive(process);
    }

    public async Task<bool> HasFirewallRuleAsync(int port, CancellationToken cancellationToken = default)
    {
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), "UDP port must be between 1 and 65535.");

        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var powershell = Path.Combine(windows, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(powershell))
            throw new FileNotFoundException("Windows PowerShell 5.1 was not found.", powershell);

        var ruleName = $"MiracastAutoConnect UDP {port}".Replace("'", "''");
        var command = "$rules = Get-NetFirewallRule -DisplayName '" + ruleName + "' -ErrorAction SilentlyContinue; " +
                      "$valid = $false; foreach ($rule in $rules) { " +
                      "$portFilter = $rule | Get-NetFirewallPortFilter; " +
                      "$addressFilter = $rule | Get-NetFirewallAddressFilter; " +
                      "if ($rule.Enabled -eq 'True' -and $rule.Direction -eq 'Inbound' -and $rule.Action -eq 'Allow' -and " +
                      "$portFilter.Protocol -eq 'UDP' -and [string]$portFilter.LocalPort -eq '" + port + "' -and " +
                      "@($addressFilter.RemoteAddress) -contains 'LocalSubnet' -and $rule.Profile -eq 'Private') { $valid = $true } }; " +
                      "if ($valid) { exit 0 } else { exit 1 }";
        var result = await new ProcessRunner().RunAsync(
            powershell, ["-NoProfile", "-Command", command], TimeSpan.FromSeconds(15), cancellationToken);
        return result.Success;
    }

    public async Task EnsureFirewallRuleAsync(
        string scriptPath, int port, CancellationToken cancellationToken = default)
    {
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), "UDP port must be between 1 and 65535.");
        if (!File.Exists(scriptPath))
            throw new FileNotFoundException("The bundled firewall setup script was not found.", scriptPath);

        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var powershell = Path.Combine(windows, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(powershell))
            throw new FileNotFoundException("Windows PowerShell 5.1 was not found.", powershell);

        // Start-Process -Verb RunAs invokes the normal UAC consent flow. Only
        // the narrowly scoped UDP rule for this selected port is elevated.
        var powershellLiteral = powershell.Replace("'", "''");
        var argumentLine = $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\" -Port {port} -EnsureFirewallRule";
        var command = "$ErrorActionPreference = 'Stop'; " +
                      $"$child = Start-Process -FilePath '{powershellLiteral}' -Verb RunAs " +
                      $"-ArgumentList '{argumentLine.Replace("'", "''")}' -Wait -PassThru; " +
                      "exit $child.ExitCode";
        var result = await new ProcessRunner().RunAsync(
            powershell, ["-NoProfile", "-Command", command], TimeSpan.FromMinutes(2), cancellationToken);
        if (!result.Success)
            throw new InvalidOperationException(
                $"Could not create the Windows Firewall rule. The UAC request may have been cancelled. {result.StandardError} {result.StandardOutput}".Trim());
    }

    public async Task<WirelessDisplayDiscovery> DiscoverTargetsAsync(
        string scriptPath, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows Miracast projection is only supported on Windows.");
        if (!File.Exists(scriptPath))
            throw new FileNotFoundException("The bundled Miracast listener script was not found.", scriptPath);

        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var powershell = Path.Combine(windows, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(powershell))
            throw new FileNotFoundException("Windows PowerShell 5.1 was not found.", powershell);

        var runner = new ProcessRunner();
        var result = await runner.RunAsync(
            powershell,
            ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", scriptPath, "-DiscoverOnly"],
            TimeSpan.FromSeconds(35), cancellationToken);
        if (!result.Success)
            throw new InvalidOperationException($"Windows projection discovery failed: {result.StandardError} {result.StandardOutput}".Trim());

        return WirelessDisplayDiscovery.Parse(result.StandardOutput);
    }

    internal static string? ExpectedTriggerIpv4(string? adbSerial) =>
        adbSerial is not null &&
        System.Net.IPEndPoint.TryParse(adbSerial, out var endpoint) &&
        endpoint.Port is >= 1 and <= 65535 &&
        endpoint.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
        !endpoint.Address.Equals(System.Net.IPAddress.Any) &&
        !endpoint.Address.Equals(System.Net.IPAddress.Broadcast) &&
        !System.Net.IPAddress.IsLoopback(endpoint.Address) &&
        adbSerial.StartsWith(endpoint.Address + ":", StringComparison.Ordinal)
            ? endpoint.Address.ToString()
            : null;

    public string Start(
        string profileId, string scriptPath, int port, string targetDeviceName, string bindAddress = "0.0.0.0",
        string? adbSerial = null, bool enableFastReconnect = false)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows Miracast projection is only supported on Windows.");
        if (!Guid.TryParse(profileId, out _))
            throw new ArgumentException("A valid saved TV profile ID is required.", nameof(profileId));
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), "UDP port must be between 1 and 65535.");
        if (string.IsNullOrWhiteSpace(targetDeviceName) || targetDeviceName == "YOUR TV NAME")
            throw new ArgumentException("Enter the TV display name shown by Windows wireless display discovery.", nameof(targetDeviceName));
        if (!File.Exists(scriptPath))
            throw new FileNotFoundException("The bundled Miracast listener script was not found.", scriptPath);

        FileSystemWatcher? staleWatcher = null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if ((_processes.TryGetValue(profileId, out var existing) && IsAlive(existing)) ||
                _startingProfiles.Contains(profileId))
                throw new InvalidOperationException("A Windows listener is already running or starting for this TV profile.");

            // Reserve both the profile and port while the process is being created. This closes
            // the race where two profiles start concurrently before either
            // child process has been inserted into _processes.
            if (_startingPorts.Contains(port) ||
                _processPorts.Any(pair => pair.Value == port &&
                    _processes.TryGetValue(pair.Key, out var owner) && IsAlive(owner)))
                throw new InvalidOperationException(
                    $"UDP port {port} is already assigned to another running or starting TV listener. Each active TV profile needs a unique port.");

            _processes.Remove(profileId);
            _processPorts.Remove(profileId);
            existing?.Dispose();
            if (_watchers.Remove(profileId, out var oldWatcher)) staleWatcher = oldWatcher;
            _logOffsets.Remove(profileId);
            _startingProfiles.Add(profileId);
            _startingPorts.Add(port);
        }
        staleWatcher?.Dispose();

        Process? process = null;
        FileSystemWatcher? watcher = null;
        var registered = false;
        try
        {
            if (!new NetworkService().IsUdpPortAvailable(port))
                throw new InvalidOperationException(
                    $"UDP port {port} is already bound by another application. Stop that listener or choose a different port.");

            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var powershell = Path.Combine(windows, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
            if (!File.Exists(powershell))
                throw new FileNotFoundException("Windows PowerShell 5.1 was not found.", powershell);

            var logDirectory = Path.Combine(DesktopProfile.Current.DirectoryPath, "logs");
            Directory.CreateDirectory(logDirectory);
            var logPath = Path.Combine(logDirectory, $"listener-{profileId}.log");
            if (File.Exists(logPath))
            {
                var previousLog = logPath + ".previous";
                try
                {
                    if (File.Exists(previousLog)) File.Delete(previousLog);
                    File.Move(logPath, previousLog);
                }
                catch
                {
                    try { File.Delete(logPath); } catch { }
                }
            }

            var start = new ProcessStartInfo
            {
                FileName = powershell,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(scriptPath) ?? AppContext.BaseDirectory
            };
            start.Environment["MAC_TRIGGER_KEY"] = TriggerKey.For(profileId);
            foreach (var arg in new[]
            {
                "-NoProfile", "-ExecutionPolicy", "Bypass", "-WindowStyle", "Hidden",
                "-File", scriptPath, "-Port", port.ToString(),
                "-SkipFirewallSetup",
                "-BindAddress", bindAddress,
                "-TargetDeviceName", targetDeviceName,
                "-LogPath", logPath
            })
                start.ArgumentList.Add(arg);

            // Only literal IPv4 ADB endpoints carry a reliable LAN source hint.
            // USB serials, IPv6 and mDNS instance names retain legacy behavior.
            if (ExpectedTriggerIpv4(adbSerial) is { } expectedAddress)
            {
                start.ArgumentList.Add("-ExpectedTriggerIPv4");
                start.ArgumentList.Add(expectedAddress);
                if (enableFastReconnect)
                    start.ArgumentList.Add("-EnableFastReconnect");
            }

            watcher = new FileSystemWatcher(logDirectory, Path.GetFileName(logPath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                IncludeSubdirectories = false,
                EnableRaisingEvents = false
            };
            watcher.Changed += (_, _) => ReadNewLogLines(profileId, logPath);
            watcher.Created += (_, _) => ReadNewLogLines(profileId, logPath);
            watcher.EnableRaisingEvents = true;

            process = Process.Start(start)
                ?? throw new InvalidOperationException("Windows PowerShell listener process could not be started.");
            var processId = process.Id;

            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _startingPorts.Remove(port);
                _startingProfiles.Remove(profileId);
                _processes[profileId] = process;
                _processPorts[profileId] = port;
                _watchers[profileId] = watcher;
                _logOffsets[profileId] = 0;
                registered = true;
            }

            process.Exited += (_, _) =>
            {
                var exitCode = -1;
                try { exitCode = process.ExitCode; } catch { }
                FileSystemWatcher? ownedWatcher = null;
                var owned = false;
                lock (_gate)
                {
                    if (_processes.TryGetValue(profileId, out var current) && ReferenceEquals(current, process))
                    {
                        _processes.Remove(profileId);
                        _processPorts.Remove(profileId);
                        _logOffsets.Remove(profileId);
                        if (_watchers.Remove(profileId, out var currentWatcher))
                            ownedWatcher = currentWatcher;
                        owned = true;
                    }
                }

                if (owned)
                {
                    ownedWatcher?.Dispose();
                    Exited?.Invoke(this, new ListenerExitedEventArgs(profileId, exitCode));
                    process.Dispose();
                }
            };

            process.EnableRaisingEvents = true;
            ReadNewLogLines(profileId, logPath);

            return $"Listener started for this TV (PID {processId}, UDP {port}). Running listeners: {RunningCount}. Log: {logPath}";
        }
        catch
        {
            lock (_gate)
            {
                _startingPorts.Remove(port);
                _startingProfiles.Remove(profileId);
                if (!registered && _processes.TryGetValue(profileId, out var current) &&
                    process is not null && ReferenceEquals(current, process))
                {
                    _processes.Remove(profileId);
                    _processPorts.Remove(profileId);
                    _logOffsets.Remove(profileId);
                }
            }

            if (!registered || !IsRunning(profileId))
            {
                watcher?.Dispose();
                StopProcess(process);
            }
            throw;
        }
    }

    private void ReadNewLogLines(string profileId, string logPath)
    {
        // A watcher can deliver adjacent writes on different threads. Keep each
        // batch in file order through delivery, without calling the UI under _gate.
        lock (_logDispatch) ReadAndDispatch(profileId, logPath);
    }

    private void ReadAndDispatch(string profileId, string logPath)
    {
        var updates = new List<ListenerStatusEventArgs>();
        lock (_gate)
        {
            if (!_processes.ContainsKey(profileId) || !File.Exists(logPath))
                return;

            try
            {
                using var stream = new FileStream(
                    logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var offset = _logOffsets.TryGetValue(profileId, out var currentOffset) ? currentOffset : 0;
                if (stream.Length < offset) offset = 0;
                if (stream.Length == offset) return;
                stream.Position = stream.Length - 1;
                if (stream.ReadByte() != '\n') return;
                stream.Position = offset;

                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true,
                    bufferSize: 1024, leaveOpen: true);
                string? line;
                while ((line = reader.ReadLine()) is not null)
                {
                    var update = ListenerStatusEventArgs.Parse(profileId, line);
                    if (update is not null) updates.Add(update);
                }
                _logOffsets[profileId] = stream.Position;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        foreach (var update in updates)
            StatusChanged?.Invoke(this, update);
    }

    public void Stop(string profileId)
    {
        Process? process = null;
        FileSystemWatcher? watcher = null;
        lock (_gate)
        {
            if (_processes.Remove(profileId, out var existing))
                process = existing;
            _processPorts.Remove(profileId);
            if (_watchers.Remove(profileId, out var existingWatcher))
                watcher = existingWatcher;
            _logOffsets.Remove(profileId);
        }
        watcher?.Dispose();
        StopProcess(process);
    }

    public void Stop()
    {
        Process[] processes;
        FileSystemWatcher[] watchers;
        lock (_gate)
        {
            processes = _processes.Values.ToArray();
            watchers = _watchers.Values.ToArray();
            _processes.Clear();
            _processPorts.Clear();
            _startingPorts.Clear();
            _startingProfiles.Clear();
            _watchers.Clear();
            _logOffsets.Clear();
        }
        foreach (var watcher in watchers) watcher.Dispose();
        foreach (var process in processes) StopProcess(process);
    }

    private static bool IsAlive(Process process)
    {
        try { return !process.HasExited; }
        catch { return false; }
    }

    private static void StopProcess(Process? process)
    {
        if (process is null) return;
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch { }
        finally { process.Dispose(); }
    }

    public void Dispose()
    {
        lock (_gate)
            _disposed = true;
        Stop();
    }
}
