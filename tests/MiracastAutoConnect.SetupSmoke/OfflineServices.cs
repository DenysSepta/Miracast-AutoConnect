using System.Windows;
using System.Windows.Input;

namespace MiracastAutoConnect.Presentation
{
    internal static class StyledConfirmation
    {
        public static bool Confirm = true;
        public static bool Ask(Window owner, string title, string description, string label,
            string cancelLabel = "Cancel", bool warning = false) => Confirm;
    }

    public static class SetupHelp
    {
        public static ICommand PlatformTools { get; } = new RoutedCommand();
        public static ICommand DeveloperOptions { get; } = new RoutedCommand();
    }
}

namespace MiracastAutoConnect.Services
{
#if TV_LAB
    // Public test vector shared with the isolated Android guest.
    internal static class TriggerKey
    {
        public static string Load(string _, Guid id) => "000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f";
    }
#endif

    internal static class LoginStartup
    {
        public static int Writes;
        private static bool _enabled;
        public static bool Enabled() => _enabled;
        public static void Set(bool enabled) { _enabled = enabled; Writes++; }
    }

#if !TV_LAB
    internal sealed class AdbToolManager
    {
        public static bool Missing;
        public string? FindAdb() => Missing ? null : "fixture";
        public Task<string> EnsureAdbAsync(IProgress<string>? progress = null)
        {
            Missing = false;
            return Task.FromResult("fixture");
        }
    }
#endif

    internal static class CompanionBuild
    {
        public static Task<string> BuildDebugAsync(string folder) => throw new NotSupportedException();
    }

#if !TV_LAB
    internal sealed class AndroidBuildToolsManager
    {
        public Task<string> EnsureBuildToolsAsync(IProgress<string>? progress = null) => Task.FromResult("fixture");
    }

    internal sealed class ApkSignatureService
    {
        public static string Package = RemoteKeySafety.CompanionPackage;
        public ApkSignatureService(ProcessRunner runner) { }
        public Task<string> ReadPackageNameAsync(string file) => Task.FromResult(Package);
        public Task<ApkSignerInfo> ReadSignerAsync(string file) => throw new NotSupportedException();
    }
    internal record ApkSignerInfo(string CertificateSha256);
#endif

    internal record NetworkAddress(string Name, string Address, string? Gateway, string InterfaceType)
    {
        public string DisplayName => Name;
    }

    internal sealed class NetworkService
    {
#if TV_LAB
        private const string Address = "127.0.0.1"; // Loopback inside the Android guest
#else
        private const string Address = "192.0.2.3";
#endif
        public IReadOnlyList<NetworkAddress> GetUsableIpv4Addresses() => [new("Ethernet", Address, null, "")];
        public bool IsUdpPortAvailable(int port) => port is > 0 and <= 65535 && port != 8888;
        public string GetSourceIpv4(string? destination) => Address;
    }

    internal record ListenerExitedEventArgs(string ProfileId, int ExitCode);

    internal sealed class WindowsListenerService
    {
        public event EventHandler<ListenerStatusEventArgs> StatusChanged { add { } remove { } }
        public event EventHandler<ListenerExitedEventArgs> Exited { add { } remove { } }
        public static bool Ambiguous { get; set; }
        private string? _id;
        public static string? ExpectedTriggerIpv4(string? serial) => serial?.Split(':')[0];
        public bool IsRunning(string id) => _id == id;
        public int RunningCount => _id == null ? 0 : 1;
        public Task<bool> HasFirewallRuleAsync(int port) => Task.FromResult(true);
        public Task EnsureFirewallRuleAsync(string script, int port) => throw new NotSupportedException();
        public Task<WirelessDisplayDiscovery> DiscoverTargetsAsync(string path) =>
            Task.FromResult(new WirelessDisplayDiscovery([new("Living room", "id", Ambiguous)], "", 1, 0));
        public string Start(string id, string script, int port, string name, string address, string? serial, bool fast)
        {
            _id = id;
            return "Listener active for " + name;
        }
        public void Stop(string id) => _id = null;
        public void Dispose() => _id = null;
    }

#if !TV_LAB
    public sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError, bool TimedOut)
    {
        public bool Success => ExitCode == 0 && !TimedOut;
    }

    public sealed class ProcessRunner
    {
        public const string Serial = "192.0.2.1:5555";
        public static bool Installed, Access, Ack, Offline, Mixed, InstallFailed;
        public static string Devices = Serial + " device model:Living_room";
        public static bool RestoreOnConnect;
        public static readonly List<string> Calls = [];
        private static string _marker = "";

        public Task<ProcessResult> RunAsync(string executable, IEnumerable<string> arguments, TimeSpan timeout,
            CancellationToken ct = default, IReadOnlyDictionary<string,string?>? environment = null,
            Action<string>? onOutputLine = null, string? standardInput = null)
        {
            if (executable != "fixture") throw new InvalidOperationException("Unexpected tool");
            var command = string.Join(' ', arguments);
            if (standardInput is not null)
            {
                if (!command.EndsWith(" shell -T") || !System.Text.RegularExpressions.Regex.IsMatch(standardInput, @" --es trigger_secret [0-9a-f]{64}\n\z"))
                    throw new InvalidOperationException("Unexpected configuration transport");
                command += " " + standardInput.Split(" --es trigger_secret")[0].Replace("'", "");
            }
            Calls.Add(command);
            Task<ProcessResult> Ok(string text = "") => Task.FromResult(new ProcessResult(0, text, "", false));
            if (command == "start-server") return Ok();
            if (command == "devices -l") return Ok("List of devices attached\n" + Devices);
            if (command == "mdns services") return Ok();
            if (command.StartsWith("pair ")) return Ok("Successfully paired");
            if (command.StartsWith("connect "))
            {
                if (RestoreOnConnect && command == "connect " + Serial) Devices = Serial + " device model:Living_room";
                return Ok("connected");
            }
            if (Offline) return Task.FromResult(new ProcessResult(1, "", "device offline", false));
            if (command.Contains("pm list features")) return Ok("feature:android.software.leanback");
            if (command.Contains("pm list packages --user"))
                return Ok(Installed ? "package:" + RemoteKeySafety.CompanionPackage : "");
            if (command.Contains(" install -r "))
            {
                if (InstallFailed) return Ok("Failure [INSTALL_FAILED_UPDATE_INCOMPATIBLE]");
                Installed = true;
                return Ok("Performing Streamed Install\r\nSuccess\r\n");
            }
            if (command.Contains("ACCESSIBILITY_SETTINGS") || command.Contains("monkey -p")) return Ok();
            if (command.Contains("secure accessibility_enabled")) return Ok("1");
            if (command.Contains("enabled_accessibility_services"))
                return Ok(Access ? RemoteKeySafety.CompanionPackage + "/.RemoteButtonService" : "");
            if (command.Contains("pm list packages -f")) return Ok("package:/system/a.apk=com.xiaomi.mitv.smartshare\npackage:/system/b.apk=com.example.background\npackage:/system/v.apk=com.android.vending");
            if (command.Contains("cmd package query-activities")) return Ok("com.xiaomi.mitv.smartshare/.Main\ncom.android.vending/.Main");
            if (command.Contains("grep mCurrentFocus")) return Ok("mCurrentFocus=Window{123 u0 com.xiaomi.mitv.smartshare/.Main}");
            if (command.Contains("pm list packages -")) return Ok();
            if (command.Contains(".CONFIGURE")) return Ok($"Broadcast completed: result={(Ack ? 43 : 0)}");
            if (command.Contains(".CAPTURE_KEY")) return Ok("Broadcast completed: result=42");
            if (command.Contains("MIRACAST_CAPTURE_")) { _marker = arguments.Last(); return Ok(); }
            if (command.Contains("logcat"))
            {
                const string prefix = "I/MiracastAutoConnect(123): ";
                var key = prefix + "REMOTE_KEY keyCode=193 keyName=KEYCODE_BUTTON_6 action=0 repeat=0";
                string[] lines = [prefix + _marker, key, Mixed ? key.Replace("193", "194") : key];
                foreach (var line in lines) onOutputLine?.Invoke(line);
                return Ok(string.Join('\n', lines));
            }
            throw new InvalidOperationException("Unexpected command " + command);
        }
    }
#endif
}
