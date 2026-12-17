using MiracastAutoConnect.Services;

const string packageName = "io.github.denyssepta.miracastautoconnect";
const string tvSerial = "test-tv:5555";
const string fixtureVariable = "MIRACAST_RECOVERY_SMOKE_FIXTURE";

// A child test process stands in for adb. No network or real TV is used.
if (args.Length != 0)
{
    if (args.SequenceEqual(new[] { "mdns", "services" }))
    {
        Console.WriteLine("List of discovered mdns services");
        Console.WriteLine("LegacyTV _adb._tcp. 192.0.2.10:5555");
        Console.WriteLine("ModernTV _adb-tls-connect._tcp. 192.0.2.11:44444");
        Console.WriteLine("ModernTV-pairing _adb-tls-pairing._tcp. [2001:db8::11]:48125");
        Console.WriteLine("Other _http._tcp. 192.0.2.12:8080");
        return 0;
    }
    if (!args.SequenceEqual(new[] { "-s", tvSerial, "shell", "pm", "list", "packages", "--user", "0", packageName }))
    {
        Console.Error.WriteLine("Unexpected package query or TV serial.");
        return 2;
    }

    switch (Environment.GetEnvironmentVariable(fixtureVariable))
    {
        case "present":
            Console.WriteLine($"package:{packageName}");
            return 0;
        case "absent":
            return 0;
        case "similar-name":
            Console.WriteLine($"package:{packageName}.other");
            return 0;
        case "disconnected":
            Console.Error.WriteLine("adb: device offline");
            return 1;
        case "invalid":
            Console.WriteLine("Error: PackageManager unavailable");
            return 0;
        default:
            return 3;
    }
}

var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Run the generated executable.");
if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("Use dotnet run, not dotnet <dll>, so the native app host can act as mock adb.");
var runner = new ProcessRunner();
var service = new TvAppService(new AdbService(runner), runner);
foreach (var (fixture, expected) in new (string Fixture, bool? Expected)[]
{
    ("present", true), ("absent", false), ("similar-name", false), ("disconnected", null), ("invalid", null)
})
{
    Environment.SetEnvironmentVariable(fixtureVariable, fixture);
    bool? observed;
    try
    {
        observed = await service.IsPackageInstalledAsync(executable, tvSerial, packageName);
    }
    catch (InvalidOperationException)
    {
        observed = null;
    }
    if (expected != observed)
    {
        Console.Error.WriteLine($"FAIL: {fixture}: expected {expected?.ToString() ?? "error"}, got {observed?.ToString() ?? "error"}.");
        return 1;
    }
    Console.WriteLine($"PASS: {fixture}");
}
var discovered = await new AdbService(runner).GetMdnsServicesAsync(executable);
if (!discovered.SequenceEqual(new[]
    {
        new AdbMdnsService("LegacyTV", "_adb._tcp.", "192.0.2.10", 5555),
        new AdbMdnsService("ModernTV", "_adb-tls-connect._tcp.", "192.0.2.11", 44444),
        new AdbMdnsService("ModernTV-pairing", "_adb-tls-pairing._tcp.", "[2001:db8::11]", 48125),
    }))
{
    Console.Error.WriteLine("FAIL: mDNS discovery should include legacy ADB and both TLS services, but ignore other services.");
    return 1;
}
Console.WriteLine("PASS: mDNS discovery (legacy and TLS)");
return 0;
