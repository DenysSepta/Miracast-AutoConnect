using System.Globalization;

namespace MiracastAutoConnect.Services;

internal static class RemoteBindings
{
    internal static int[] Parse(string csv) => csv.Split(',')
        .Select(value => int.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var code) &&
            code is >= 0 and <= 65535 ? code : -1)
        .Where(code => code >= 0).Distinct().ToArray();

    internal static string Format(IEnumerable<int> codes) =>
        string.Join(",", codes.Select(code => code.ToString(CultureInfo.InvariantCulture)));

    internal static int[] Apply(int[] existing, int code, int? replace) =>
        replace is int previous && existing.Contains(previous)
            ? existing.Select(key => key == previous ? code : key).Distinct().ToArray()
            : existing.Append(code).Distinct().ToArray();
}
