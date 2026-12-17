using MiracastAutoConnect.Models;
using MiracastAutoConnect.Services;
using System.Net;
using System.Net.Sockets;

using var scratch = new TemporarySettingsDirectory();
var root = scratch.Path;
var main = Path.Combine(root, "settings.json");
var backup = main + ".bak";
static void Check(string name, bool pass)
{
    if (!pass) throw new Exception(name);
    Console.WriteLine($"PASS: {name}");
}

var original = DesktopProfile.Current;
const string exe = @"C:\Program Files\Miracast\MiracastAutoConnect.exe";
const string key = "DenysSepta.MiracastAutoConnect";
static KeyValuePair<string,string> Login(string name, string path = exe) =>
    new(key + ".Profile." + name, $"\"{path}\" --profile {name} --background");
static string? Resolve(params KeyValuePair<string,string>[] registrations) =>
    DesktopProfile.MatchSignInProfile(exe, registrations, n => n is "living" or "office");
Check("double-click restores the unique sign-in profile before instance selection",
    DesktopProfile.Select([], () => Resolve(Login("living"))) && DesktopProfile.Current.Name == "living" &&
    DesktopProfile.Current.Suffix == ".Profile.living");
Check("an explicit profile takes precedence over sign-in",
    DesktopProfile.Select(["--profile","office"], () => throw new Exception()) && DesktopProfile.Current.Name == "office");
Check("explicit default still opens the original settings",
    DesktopProfile.Select(["--default"], () => throw new Exception()) && DesktopProfile.Current.Name == null);
Check("other installations and deleted profiles do not override the original settings",
    Resolve(Login("office", @"D:\Other\MiracastAutoConnect.exe"), Login("deleted")) == null);
Check("multiple startup profiles never silently select a named profile",
    Resolve(Login("living"), Login("office")) == null &&
    Resolve(Login("living"), new(key, $"\"{exe}\" --background")) == null);
Check("registry key and arguments must match exactly",
    Resolve(new KeyValuePair<string,string>(Login("living").Key, Login("office").Value)) == null &&
    Resolve(new KeyValuePair<string,string>(Login("living").Key, Login("living").Value + " extra")) == null &&
    Resolve(Login("../bad")) == null);
Check("named profiles isolate settings, activation and startup",
    DesktopProfile.Select(["--profile", "TV-1"]) && DesktopProfile.Current.Suffix == ".Profile.tv-1" &&
    DesktopProfile.Current.Arguments == " --profile tv-1" &&
    DesktopProfile.Current.DirectoryPath == Path.Combine(original.DirectoryPath, "profiles", "profile-tv-1"));
Check("invalid names never select a path or fall back to default",
    !DesktopProfile.Select(["--profile", "../bad"]) && !DesktopProfile.Select(["--profile"]) &&
    DesktopProfile.Current.Name == "tv-1");
Check("default launch keeps original data and instance names",
    DesktopProfile.Select([]) && DesktopProfile.Current.DirectoryPath == original.DirectoryPath &&
    DesktopProfile.Current.Suffix == "" && DesktopProfile.Current.Arguments == "");
var svc = new SettingsService(root);
var defaults = svc.Load();
Check("fresh install starts with default UDP port and no profiles",
    defaults.DefaultUdpPort == 8888 && defaults.TvProfiles.Count == 0);
Check("tray, notifications and startup options have populated defaults",
    defaults.ShowTrayIcon && defaults.EnableNotifications && defaults.AutoStartListeners && defaults.CloseToTray);
defaults.AutoStartListeners = false;
defaults.ShowTrayIcon = false;
defaults.EnableNotifications = false;
defaults.CloseToTray = false;
var first = new TvProfile { DisplayName = "TV 1", AdbSerial="192.0.2.10:5555", UdpPort=8888 };
var second = new TvProfile { DisplayName = "TV 2", AdbSerial="192.0.2.11:5555", UdpPort=8888 };
Check("fast reconnect defaults off for both new TV profiles", !first.EnableFastReconnect && !second.EnableFastReconnect);
first.EnableFastReconnect = true;
defaults.TvProfiles.AddRange([first, second]);
svc.Save(defaults);
var loaded = new SettingsService(root).Load();
Check("all four booleans stay disabled after save and relaunch",
    !loaded.AutoStartListeners && !loaded.ShowTrayIcon && !loaded.EnableNotifications && !loaded.CloseToTray);
Check("separate TV profiles retain identities and do not silently rewrite conflicting ports",
    loaded.TvProfiles.Count == 2 && loaded.TvProfiles[0].Id != loaded.TvProfiles[1].Id && loaded.TvProfiles.All(x=>x.UdpPort==8888));

Check("fast reconnect setting is isolated and persists per profile", loaded.TvProfiles[0].EnableFastReconnect && !loaded.TvProfiles[1].EnableFastReconnect);

defaults.TvProfiles[0].DisplayName = "New name";
svc.Save(defaults);
File.WriteAllText(main, "{broken json");
var brokenCycle = new SettingsService(root);
var restored = brokenCycle.Load();
Check("corrupt primary is preserved and does not replace valid backup",
    restored.TvProfiles[0].DisplayName == "TV 1" && File.Exists(backup) &&
    Directory.GetFiles(root, "settings.json.corrupt-*").Length == 1 &&
    brokenCycle.LastLoadWarning?.Contains("restored", StringComparison.Ordinal) == true);
File.Delete(main);
var missingCycle = new SettingsService(root);
Check("missing primary restores last good backup",
    missingCycle.Load().TvProfiles.Count == 2 && File.Exists(main) &&
    missingCycle.LastLoadWarning?.Contains("missing", StringComparison.Ordinal) == true);
Check("settings save leaves no temporary files", Directory.GetFiles(root, "*.tmp").Length == 0);

var dirty = new AppSettings {DefaultUdpPort=70000, TvProfiles=[
    new() { Id="invalid", UdpPort=-1, ReceiverPackage="invalid package", PreferredPcAddress="not an address", AndroidTriggerKeyCodes="193,99999" },
    new() { Id="invalid", DisplayName="  TV 2  " },
]};
svc.Save(dirty);
var cleaned = new SettingsService(root).Load();
Check("malformed fields normalize without dropping entire profiles",
    cleaned.TvProfiles.Count == 2 && cleaned.TvProfiles[0].UdpPort == 8888 && cleaned.DefaultUdpPort == 8888 &&
    cleaned.TvProfiles[0].ReceiverPackage is null && cleaned.TvProfiles[0].PreferredPcAddress is null &&
    cleaned.TvProfiles[0].AndroidTriggerKeyCodes == "193,194" &&
    cleaned.TvProfiles[1].DisplayName == "TV 2" &&
    cleaned.TvProfiles.All(x=>Guid.TryParse(x.Id, out _)) && cleaned.TvProfiles[0].Id != cleaned.TvProfiles[1].Id);

var net = new NetworkService();
Check("invalid UDP ports are rejected", !net.IsUdpPortAvailable(0) && !net.IsUdpPortAvailable(65536));
int port;
using (var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
{
    port = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
    Check("an already occupied UDP port is detected", !net.IsUdpPortAvailable(port, IPAddress.Loopback));
}
Check("a released UDP port is available again", net.IsUdpPortAvailable(port, IPAddress.Loopback));

sealed class TemporarySettingsDirectory : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("miracast-settings-smoke-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
