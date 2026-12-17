using System.Text.RegularExpressions;

namespace MiracastAutoConnect.Services;

public sealed record ApkSignerInfo(string CertificateSha256, string ToolPath, string RawOutput);

/// <summary>
/// Reads APK signer certificates using Google's Android SDK apksigner.
/// This inspects public certificate fingerprints only; it cannot recover a private signing key.
/// </summary>
public sealed class ApkSignatureService
{
    private readonly ProcessRunner _runner;

    public ApkSignatureService(ProcessRunner runner) => _runner = runner;

    public async Task<ApkSignerInfo> ReadSignerAsync(string apkPath, CancellationToken ct = default)
    {
        if (!File.Exists(apkPath))
            throw new FileNotFoundException("APK file was not found.", apkPath);

        var tool = FindApkSigner();
        if (tool is null)
            throw new InvalidOperationException(
                "Google apksigner was not found. Install Android SDK Build-Tools (for example 36.0.0), " +
                "or set ANDROID_SDK_ROOT / ANDROID_HOME to an SDK containing build-tools.");

        // Google's Windows apksigner.bat requires Java. Provision a private
        // Temurin JRE only when the PC has no compatible Java 17+ runtime.
        var javaHome = await new JavaRuntimeManager().EnsureJavaAsync(ct);
        var javaBin = Path.Combine(javaHome, "bin");
        var javaExe = Path.Combine(javaBin, "java.exe");
        var javaDirectory = File.Exists(javaExe) ? javaBin : javaHome;
        var environment = new Dictionary<string, string?>
        {
            ["JAVA_HOME"] = File.Exists(javaExe) ? javaHome : null,
            ["PATH"] = javaDirectory + Path.PathSeparator +
                       (Environment.GetEnvironmentVariable("PATH") ?? "")
        };

        ProcessResult result;
        if (tool.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) ||
            tool.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
        {
            // cmd.exe /s /c requires an extra outer quote pair when the
            // batch-file path itself is quoted. Without it, cmd can strip the
            // wrong quotes when either the SDK or APK path contains spaces.
            var command = $"\"\"{tool}\" verify --print-certs \"{apkPath}\"\"";
            result = await _runner.RunAsync(
                Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
                ["/d", "/s", "/c", command],
                TimeSpan.FromSeconds(45), ct, environment);
        }
        else
        {
            result = await _runner.RunAsync(
                tool, ["verify", "--print-certs", apkPath],
                TimeSpan.FromSeconds(45), ct, environment);
        }

        var output = result.StandardOutput + Environment.NewLine + result.StandardError;
        if (!result.Success)
            throw new InvalidOperationException($"apksigner could not verify the APK. {output}".Trim());

        var matches = Regex.Matches(output,
            @"Signer #\d+ certificate SHA-256 digest:\s*(?<digest>[A-Fa-f0-9:]{64,95})",
            RegexOptions.IgnoreCase);
        if (matches.Count == 0)
            throw new InvalidOperationException(
                "apksigner verified the APK but did not report a SHA-256 signer certificate digest. " + output);

        // Compare the complete signer set, not just signer #1.
        var digests = matches
            .Select(match => match.Groups["digest"].Value.Replace(":", "").ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase);
        var digest = string.Join(";", digests);
        return new ApkSignerInfo(digest, tool, output.Trim());
    }

    public async Task<string> ReadPackageNameAsync(string apkPath, CancellationToken ct = default)
    {
        if (!File.Exists(apkPath))
            throw new FileNotFoundException("APK file was not found.", apkPath);

        var signerTool = FindApkSigner();
        if (signerTool is null)
            throw new InvalidOperationException("Android SDK Build-Tools with apksigner and aapt are required to validate the APK.");

        var aaptPath = Path.Combine(Path.GetDirectoryName(signerTool)!, "aapt.exe");
        if (!File.Exists(aaptPath))
            throw new InvalidOperationException($"Android SDK aapt.exe was not found beside apksigner: {aaptPath}");

        var result = await _runner.RunAsync(
            aaptPath, ["dump", "badging", apkPath], TimeSpan.FromSeconds(30), ct);
        if (!result.Success)
            throw new InvalidOperationException($"Could not read APK manifest package name. {result.StandardError}");

        var match = Regex.Match(result.StandardOutput,
            @"^package: name='(?<name>[A-Za-z0-9_]+(?:\.[A-Za-z0-9_]+)+)'",
            RegexOptions.Multiline);
        if (!match.Success)
            throw new InvalidOperationException("The selected APK does not contain a readable Android package name.");

        return match.Groups["name"].Value;
    }

    private static string? FindApkSigner()
    {
        var candidates = new List<string>();
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        candidates.AddRange(path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(p => Path.Combine(p.Trim('"'), "apksigner.bat")));

        var roots = new[]
        {
            Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT"),
            Environment.GetEnvironmentVariable("ANDROID_HOME"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DenysSepta", "MiracastAutoConnect", "android-sdk")
        }.Where(root => !string.IsNullOrWhiteSpace(root)).Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var root in roots)
        {
            var buildTools = Path.Combine(root!, "build-tools");
            if (!Directory.Exists(buildTools)) continue;
            foreach (var version in Directory.EnumerateDirectories(buildTools)
                         .OrderByDescending(version => version, StringComparer.OrdinalIgnoreCase))
            {
                candidates.Add(Path.Combine(version, "apksigner.bat"));
                candidates.Add(Path.Combine(version, "apksigner.exe"));
            }
        }

        return candidates.FirstOrDefault(tool =>
            File.Exists(tool) &&
            File.Exists(Path.Combine(Path.GetDirectoryName(tool)!, "aapt.exe")));
    }
}
