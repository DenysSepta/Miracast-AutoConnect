namespace MiracastAutoConnect.Services;

internal sealed record AdbDiscoveryFeedback(string Headline, string Message)
{
    internal static AdbDiscoveryFeedback Format(int televisions, int unauthorized, int offline, int pairing,
        int endpoints, int nonTv, int probeErrors, int other, bool mdnsUnavailable)
    {
        static string Count(int count, string singular, string plural) =>
            $"{count} {(count == 1 ? singular : plural)}";
        var found = televisions > 0
            ? $"Found {Count(televisions, "Android TV", "Android TVs")}."
            : probeErrors > 0 || mdnsUnavailable
                ? "No Android TV confirmed."
                : "No Android TV found.";
        var statuses = new List<string>();
        var next = televisions == 1 ? "Your TV is selected under Saved TVs." : "Choose the intended TV under Saved TVs.";
        if (probeErrors > 0) statuses.Add($"{Count(probeErrors, "device", "devices")} could not be identified.");
        if (nonTv > 0) statuses.Add($"{Count(nonTv, "connected device does", "connected devices do")} not report Android TV support.");
        if (other > 0) statuses.Add($"{Count(other, "device is", "devices are")} not ready.");
        if (offline > 0) statuses.Add($"{Count(offline, "device is", "devices are")} offline.");
        if (unauthorized > 0) statuses.Add($"{Count(unauthorized, "device needs", "devices need")} authorization.");
        if (pairing > 0) statuses.Add($"{Count(pairing, "pairing address", "pairing addresses")} available.");
        if (mdnsUnavailable) statuses.Add("Network discovery was unavailable.");
        if (televisions == 0)
            next = unauthorized > 0 ? "Accept the debugging prompt on the TV, then search again."
                : pairing > 0 ? "Enter the code shown on the TV and use Pair or connect below."
                : endpoints > 0 ? "Select the TV’s ADB address below, then choose Pair or connect."
                : offline > 0 ? "Make sure the TV is awake and debugging is on, then search again."
                : probeErrors > 0 ? "Open Diagnostics for details, or enter the TV’s ADB address manually."
                : mdnsUnavailable ? "Enter the ADB address shown on the TV under Enter connection details manually."
                : "Enable network debugging on the TV, then retry or enter its ADB address manually.";
        return new(found, string.Join(" ", new[] { found }.Concat(statuses).Append(next)));
    }
}


// Progress<T> posts updates to the UI context; a callback may arrive after the
// operation completes. Keep a per-run buffer so it cannot change the final state.
internal sealed class AdbDiscoveryDiagnostics
{
    internal const string Running = "Discovery is running…";
    private readonly List<string> _setup = [];
    private bool _finished;

    internal string? Report(string message)
    {
        if (_finished) return null;
        _setup.Add(message);
        return string.Join(Environment.NewLine, new[] { Running }.Concat(_setup));
    }

    internal string Complete(string headline, IEnumerable<string> results) =>
        Finish($"ADB discovery completed. {headline}", results);

    internal string Fail(string error) => Finish("ADB discovery failed.", new[] { error });

    private string Finish(string headline, IEnumerable<string> results)
    {
        _finished = true;
        var details = new[] { headline }.Concat(results);
        if (_setup.Count != 0)
            details = details.Concat(new[] { "", "Earlier setup steps:" }).Concat(_setup);
        return string.Join(Environment.NewLine, details);
    }
}
