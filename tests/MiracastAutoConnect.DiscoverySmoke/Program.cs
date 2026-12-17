using MiracastAutoConnect.Services;

static void Check(bool success, string label)
{
    if (!success) throw new InvalidOperationException(label);
    Console.WriteLine($"PASS {label}");
}

static AdbDiscoveryFeedback Feedback(int tv = 0, int unauthorized = 0, int offline = 0, int pair = 0,
    int endpoint = 0, int nonTv = 0, int error = 0, int other = 0, bool mdnsUnavailable = false) =>
    AdbDiscoveryFeedback.Format(tv, unauthorized, offline, pair, endpoint, nonTv, error, other, mdnsUnavailable);

Check(Feedback().Message.Contains("Enable network debugging"), "empty result points to device setup");
Check(Feedback(unauthorized: 1).Message.Contains("Accept the debugging prompt"), "authorization next step");
Check(Feedback(offline: 1).Message.Contains("1 device is offline"), "offline is distinct");
Check(Feedback(pair: 2, endpoint: 1).Message.Contains("2 pairing addresses") &&
      Feedback(pair: 2, endpoint: 1).Message.Contains("Enter the code"), "pairing count and code instruction");
Check(Feedback(endpoint: 1).Message.Contains("Select the TV’s ADB address"), "connection endpoint is offered without pairing");
Check(Feedback(nonTv: 1).Message.Contains("does not report Android TV support"), "non-TV is distinct from empty");
Check(Feedback(error: 1).Headline == "No Android TV confirmed." &&
      Feedback(error: 1).Message.Contains("Diagnostics"), "probe failure reports uncertainty and details");
Check(Feedback(other: 2).Message.Contains("2 devices are not ready"), "other ADB states acknowledged");
Check(Feedback(mdnsUnavailable: true).Headline == "No Android TV confirmed." &&
      Feedback(mdnsUnavailable: true).Message.Contains("manually"), "mDNS failure preserves manual path");
Check(Feedback(tv: 1, unauthorized: 1).Message.Contains("Found 1 Android TV.") &&
      Feedback(tv: 1, unauthorized: 1).Message.Contains("needs authorization"), "mixed results retain TV count and warning");
Check(Feedback(tv: 2).Message.Contains("Choose the intended TV"), "multiple TVs require explicit choice");

static string DeviceOutput(string json, string counts) =>
    $"MIRACAST_TARGET_COUNTS={counts}{Environment.NewLine}MIRACAST_VERIFIED_TARGETS_B64=" +
    Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(json));

var discovered = WirelessDisplayDiscovery.Parse(DeviceOutput("""
    [
      { "Name": "Example TV", "Id": "identity-a" },
      { "Name": "example tv", "Id": "identity-b" },
      { "Name": "example tv", "Id": "IDENTITY-B" },
      { "Name": "ТВ Denys's", "Id": "identity-c" }
    ]
    """, "4,2,1"));
Check(discovered.Targets.Count == 3 && discovered.Targets.Count(t => t.Ambiguous) == 2,
    "distinct same-name identities are kept and flagged, duplicate ID is not a new device");
Check(discovered.Targets.Last().Name == "ТВ Denys's" && !discovered.Targets.Last().Ambiguous,
    "UTF-8 display names preserve apostrophes and non-ASCII text");
Check(discovered.RawOutput.Contains("identity-a") && !discovered.RawOutput.Contains("MIRACAST_VERIFIED_TARGETS_B64"),
    "readable details retained without exposing the encoded transport payload");
Check(discovered.WiredCount == 2 && discovered.UnverifiedCount == 1,
    "wired and unverified counts are carried separately");
Check(WirelessDisplayDiscovery.Parse(DeviceOutput("[]", "0,2,0")).Targets.Count == 0,
    "wired-only results do not become selectable");
Check(WirelessDisplayDiscovery.Parse(DeviceOutput("[]", "0,0,1")).Targets.Count == 0,
    "unverified outputs do not become selectable");

foreach (var malformed in new[] {
    "Device: Name='Generic Monitor' Id='wired'.",
    DeviceOutput("[{}]", "1,0,0"),
    DeviceOutput("[]", "1,0,0"),
    "MIRACAST_TARGET_COUNTS=0,0,0\nMIRACAST_VERIFIED_TARGETS_B64=@#?"
})
{
    try
    {
        _ = WirelessDisplayDiscovery.Parse(malformed);
        throw new InvalidOperationException("Accepted a malformed or unverified discovery result");
    }
    catch (InvalidDataException) { }
}
Console.WriteLine("PASS unverified legacy logs and malformed payloads fail closed");

var network = new NetworkService();
Check(new[] { "", "0.0.0.0", "127.0.0.1", "::1", "255.255.255.255", "hostname" }
    .All(address => network.GetSourceIpv4(address) is null), "automatic route refuses unusable or unverified destination forms");


var diagnostics = new AdbDiscoveryDiagnostics();
Check(diagnostics.Report("ADB was checked.")?.StartsWith(AdbDiscoveryDiagnostics.Running) == true,
    "only active discovery reports that it is running");
var completed = diagnostics.Complete("Found 1 Android TV.", ["Verified endpoint listed."]);
Check(completed.StartsWith("ADB discovery completed. Found 1 Android TV.") &&
      completed.Contains("Verified endpoint listed.") &&
      completed.Contains("Earlier setup steps:") &&
      !completed.Contains(AdbDiscoveryDiagnostics.Running),
    "successful diagnostic replaces active text and preserves results and setup steps");
Check(diagnostics.Report("Late progress callback") is null,
    "late callbacks cannot overwrite completed diagnostics");
var failedRun = new AdbDiscoveryDiagnostics();
var failed = failedRun.Fail("ADB did not start.");
Check(failed.StartsWith("ADB discovery failed.") && failed.Contains("ADB did not start.") &&
      !failed.Contains(AdbDiscoveryDiagnostics.Running) && failedRun.Report("Late progress callback") is null,
    "failed diagnostic replaces active text, preserves the cause and rejects late callbacks");
