namespace MiracastAutoConnect.Services;

internal static class CompanionBuild
{
    internal static async Task<string> BuildDebugAsync(string project)
    {
        if (!File.Exists(Path.Combine(project, "settings.gradle.kts")) ||
            !File.Exists(Path.Combine(project, "app", "build.gradle.kts")))
            throw new InvalidOperationException("Choose the android-companion directory from the project source checkout.");

        // Resolve the installed Gradle distribution outside the chosen source tree.
        var gradle = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(path => path.Trim('"')).Where(Path.IsPathFullyQualified)
            .Select(path => Path.Combine(path, "gradle.bat")).FirstOrDefault(File.Exists);
        if (gradle == null)
            throw new InvalidOperationException("Install Gradle 9.4.1 on PATH, JDK 17 and Android SDK 36.1, or choose a signed APK.");

        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var result = await new ProcessRunner().RunAsync(cmd,
            ["/d", "/v:off", "/c", "call", @"%MIRACAST_GRADLE%", "--no-daemon", ":app:assembleDebug"],
            TimeSpan.FromMinutes(10),
            environment: new Dictionary<string, string?> { ["MIRACAST_GRADLE"] = $"\"{gradle}\"" },
            workingDirectory: project);
        var apk = Path.Combine(project, "app", "build", "outputs", "apk", "debug", "app-debug.apk");
        if (!result.Success || !File.Exists(apk))
            throw new InvalidOperationException(result.TimedOut ? "Build timed out. Choose a signed APK or retry."
                : $"Gradle could not build the companion. Check JDK 17 and Android SDK 36.1. {result.StandardError.Trim()}");
        return apk;
    }
}
