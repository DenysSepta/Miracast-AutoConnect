using System.Globalization;
using System.Text;
using System.Text.Json;

namespace MiracastAutoConnect.Services;

public sealed record WirelessDisplayChoice(string Name, string Id, bool Ambiguous)
{
    public string Label => Ambiguous ? $"{Name} (same name as another display)" : Name;
}

public sealed record WirelessDisplayDiscovery(IReadOnlyList<WirelessDisplayChoice> Targets, string RawOutput,
    int WiredCount, int UnverifiedCount)
{
    private const string TargetsPrefix = "MIRACAST_VERIFIED_TARGETS_B64=";
    private const string CountsPrefix = "MIRACAST_TARGET_COUNTS=";

    internal static WirelessDisplayDiscovery Parse(string output)
    {
        var lines = output.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
        var targetsTokens = lines.Where(line => line.StartsWith(TargetsPrefix, StringComparison.Ordinal)).ToArray();
        var countTokens = lines.Where(line => line.StartsWith(CountsPrefix, StringComparison.Ordinal)).ToArray();
        if (targetsTokens.Length != 1 || countTokens.Length != 1)
            throw new InvalidDataException("The listener did not return verifiable Miracast results. Reinstall the matching Windows package.");

        var counts = countTokens[0][CountsPrefix.Length..].Split(',');
        if (counts.Length != 3 || !TryCount(counts[0], out var verified) ||
            !TryCount(counts[1], out var wired) || !TryCount(counts[2], out var unverified))
            throw new InvalidDataException("The listener returned invalid Miracast discovery counts.");

        if (targetsTokens[0].Length > 262144)
            throw new InvalidDataException("The listener returned an unexpectedly large Miracast device list.");

        Candidate?[] candidates;
        try
        {
            var json = Convert.FromBase64String(targetsTokens[0][TargetsPrefix.Length..]);
            candidates = JsonSerializer.Deserialize<Candidate?[]>(json) ?? throw new JsonException();
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            throw new InvalidDataException("The listener returned invalid Miracast discovery data.", ex);
        }

        if (candidates.Length != verified ||
            candidates.Any(item => string.IsNullOrWhiteSpace(item?.Name) || string.IsNullOrWhiteSpace(item.Id)))
            throw new InvalidDataException("The listener returned incomplete Miracast device identities.");

        var devices = candidates.Select(item => item!)
            .DistinctBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var ambiguous = devices.GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var choices = devices.Select(item => new WirelessDisplayChoice(item.Name!, item.Id!, ambiguous.Contains(item.Name))).ToArray();
        var diagnosticLines = lines.Where(line =>
            !line.StartsWith(TargetsPrefix, StringComparison.Ordinal) && !line.StartsWith(CountsPrefix, StringComparison.Ordinal));
        var diagnostic = string.Join(Environment.NewLine, diagnosticLines
            .Concat(new[] { $"Verified Miracast results: {verified}", $"Known local/wired outputs excluded: {wired}", $"Unverified outputs excluded: {unverified}" })
            .Concat(choices.Select(item => $"{item.Label} | {item.Id}"))).Trim();
        return new(choices, diagnostic, wired, unverified);
    }

    private static bool TryCount(string value, out int count) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out count) && count >= 0;

    private sealed record Candidate(string? Name, string? Id);
}
